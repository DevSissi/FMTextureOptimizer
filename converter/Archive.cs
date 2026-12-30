using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace FMTextureOptimizer.Converter;

internal enum Phase { Scanning, PriorPack, Encoding, Mapping, Merging, Verifying, Publishing, Restoring, CheckingOriginals, DeletingOriginals }
internal record JobProgress(Phase Phase, int Current, int Total, string Path = "", int Skipped = 0);
internal record Input(string Path, long Size, string Group, long ModifiedUtc, bool Linked, string? OriginalPath = null)
{
    internal string Source(string root) => OriginalPath ?? System.IO.Path.Combine(root, Path);
}

internal record SourceGroup(string Key, int Count, long Bytes, int TotalCount, long TotalBytes)
{
    internal string Title => Key == "." ? "本层图片" : Path.GetFileName(Key);
}

internal record Selection(string Root, List<Input> Files, SourceGroup[] Groups, string[] Children,
    IReadOnlyDictionary<string, string>? Roots = null)
{
    internal long SourceSize => Files.Sum(item => item.Size);
    internal string Destination => PackLayout.Current.At(Root);
    internal bool VirtualRoot => Roots != null;
}

internal record Issue(string Path, string Error);
internal record EncodeResult(int Converted, List<Issue> Skipped, List<string> Normalized);
internal sealed class ForeignPackException(string directory, Exception? inner = null)
    : Exception($"Unrecognized texture pack: {directory}", inner);
internal sealed class MissingOriginalException(string file) : Exception($"Original image or XML unavailable: {file}");

internal sealed record PackLayout(string Folder, string Data)
{
    internal static readonly PackLayout Current = new("FMTextureOptimizer", "textures.bin");
    internal static readonly PackLayout Legacy = new("FacePackLab.cache", "data.bin");

    internal string At(string root) => Path.Combine(root, Folder);

    internal bool IsOutput(string name) => name.Equals(Folder, StringComparison.OrdinalIgnoreCase);

    internal bool IsTemporary(string name) =>
        name.StartsWith(Folder + ".", StringComparison.OrdinalIgnoreCase) &&
        (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith(".old", StringComparison.OrdinalIgnoreCase));
}

// 只扫描原图和配置，输出到由任务管理器持有的临时文件。发布、合并与原件管理均由调用方负责。
internal static class Archive
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static bool OutputDirectory(string name) =>
        PackLayout.Current.IsOutput(name) || PackLayout.Legacy.IsOutput(name);

    private static bool SkipDirectory(string name) =>
        OutputDirectory(name) || PackLayout.Current.IsTemporary(name) || PackLayout.Legacy.IsTemporary(name);

    internal static Selection Scan(string directory, CancellationToken token, IProgress<JobProgress>? progress = null) =>
        ScanTree(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), null, token, progress);

    /// <summary>将无共同根的来源作为并列顶层目录。实际路径只用于本次读取，不写入 BIN。</summary>
    internal static Selection ScanFolders(IReadOnlyList<string> directories, CancellationToken token,
        IProgress<JobProgress>? progress = null)
    {
        if (directories.Count == 0) throw new ArgumentException("No source folders.");
        var paths = directories.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(Names).ToArray();
        // 提前去掉被其他选项包含的子目录，避免重复扫描或虚构第二份不同的相对路径。
        var selected = paths.Where(path => !paths.Any(other =>
            !Names.Equals(path, other) && path.StartsWith(other, StringComparison.OrdinalIgnoreCase) &&
            (Path.EndsInDirectorySeparator(other) || path[other.Length] == Path.DirectorySeparatorChar))).ToArray();
        if (selected.Length == 1) return Scan(selected[0], token, progress);
        return ScanTree(Path.GetDirectoryName(selected[0])!, SourceRoots(selected), token, progress);
    }

    private static Dictionary<string, string> SourceRoots(string[] selected)
    {
        var keys = selected.Select(path => Path.GetFileName(path)).ToArray();
        if (keys.Any(string.IsNullOrEmpty)) throw new InvalidDataException("Select folders below the drive root.");
        var parents = selected.Select(Directory.GetParent).ToArray();
        // 只为重名来源补足真实父级。逻辑根不能互为父子，否则按目录勾选可能连带另一个物理来源。
        for (int depth = 1; ; depth++)
        {
            var roots = new Dictionary<string, string>(Names);
            var conflicts = new HashSet<string>(Names);
            for (int i = 0; i < keys.Length; i++)
                if (!roots.TryAdd(keys[i], selected[i])) conflicts.Add(keys[i]);
            foreach (var key in roots.Keys)
                if (TextureMappings.ResolveRoot(roots, key) != null) conflicts.Add(key);
            if (conflicts.Count == 0) return roots;
            for (int i = 0; i < keys.Length; i++)
            {
                if (!conflicts.Contains(keys[i])) continue;
                if (parents[i] is { Parent: not null } parent)
                {
                    keys[i] = parent.Name + "/" + keys[i];
                    parents[i] = parent.Parent;
                    continue;
                }
                // 跨卷同路径无法再用父级区分。标识不随选择顺序变化，也不把卷名或共享路径带进图包。
                string identity = selected[i].ToUpperInvariant() + "\n" + depth;
                string id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))[..12];
                keys[i] = $"来源-{id}/{Path.GetFileName(selected[i])}";
            }
        }
    }

    private static Selection ScanTree(string root, Dictionary<string, string>? roots, CancellationToken token,
        IProgress<JobProgress>? progress)
    {
        token.ThrowIfCancellationRequested();
        var files = new List<Input>();
        var groups = new List<SourceGroup>();
        var children = new HashSet<string>(Names);
        var clock = Stopwatch.StartNew();
        var ancestors = new HashSet<string>(Names);

        SourceGroup Visit(DirectoryInfo folder, string key, bool linked)
        {
            token.ThrowIfCancellationRequested();
            if (SkipDirectory(folder.Name)) throw new ForeignPackException(folder.FullName);
            if (!folder.Exists) throw new DirectoryNotFoundException(folder.FullName);
            // 联接指向的目录可能也是图包，仅在实际目标回到祖先时阻止递归。
            var target = folder.ResolveLinkTarget(true);
            linked |= target != null;
            var resolved = target?.FullName ?? folder.FullName;
            if (!ancestors.Add(resolved)) throw new IOException($"Directory cycle: {folder.FullName}");
            int count = 0, nested = 0;
            long bytes = 0, nestedBytes = 0;
            string prefix = key == "." ? "" : key + "/";
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (entry is DirectoryInfo child)
                {
                    if (SkipDirectory(child.Name))
                    {
                        if (key != "." && OutputDirectory(child.Name)) children.Add(key);
                        continue;
                    }
                    var summary = Visit(child, prefix + child.Name, linked);
                    nested += summary.TotalCount;
                    nestedBytes += summary.TotalBytes;
                }
                else if (entry is FileInfo file && TextureMappings.IsImage(file.Name))
                {
                    string path = prefix + file.Name;
                    files.Add(new(path, file.Length, key, file.LastWriteTimeUtc.Ticks,
                        linked || (file.Attributes & FileAttributes.ReparsePoint) != 0,
                        roots == null ? null : file.FullName));
                    count++;
                    bytes += file.Length;
                    if (clock.ElapsedMilliseconds >= 120)
                    {
                        progress?.Report(new(Phase.Scanning, files.Count, 0, path));
                        clock.Restart();
                    }
                }
            }
            ancestors.Remove(resolved);
            // 根节点只代表散图，其他节点分别保留直属数量及包含下级的总计。
            var result = new SourceGroup(key, count, bytes, key == "." ? count : count + nested,
                key == "." ? bytes : bytes + nestedBytes);
            if (key != "." || count != 0) groups.Add(result);
            return result;
        }

        if (roots == null) Visit(new DirectoryInfo(root), ".", false);
        else foreach (var (name, path) in roots) Visit(new DirectoryInfo(path), name, false);
        files.Sort((a, b) => Names.Compare(a.Path, b.Path));
        for (int i = 1; i < files.Count; i++)
            if (Names.Equals(files[i - 1].Path, files[i].Path))
                throw new InvalidDataException($"Case-insensitive path collision: {files[i].Path}");
        return new(root, files, groups.OrderBy(g => g.Key == ".").ThenBy(g => g.Key, Names).ToArray(),
            children.Order(Names).ToArray(), roots);
    }

    /// <summary>编码指定图片并生成单文件临时包。全部失败时不创建文件，调用方负责清理被取消的批次。</summary>
    internal static EncodeResult Encode(Selection input, string newFile, CancellationToken token,
        IProgress<JobProgress>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        int jobs = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        using var workers = new ThreadLocal<PortraitEncoder>(() => new PortraitEncoder());
        var options = new ParallelOptions { MaxDegreeOfParallelism = jobs, CancellationToken = token };
        var timer = Stopwatch.StartNew();
        var skipped = new List<Issue>();
        var corrected = new List<string>();
        var images = new List<BinImage>(input.Files.Count);
        var frames = new Dictionary<byte[], (int Frame, PortraitKind Pixels, bool Corrected)>(new SourceComparer());
        int processed = 0;
        BinWriter? writer = null;
        try
        {
            // 并行批次只保留少量图像缓冲区，按扫描顺序写入，避免线程调度改变映射优先级。
            foreach (var group in input.Files.Chunk(jobs * 2))
            {
                var encoded = new EncodedImage[group.Length];
                var hashes = new byte[group.Length][];
                var errors = new string?[group.Length];
                var pending = new ConcurrentDictionary<byte[], Lazy<EncodedImage>>(jobs, group.Length, frames.Comparer);
                Parallel.For(0, group.Length, options, i =>
                {
                    var item = group[i];
                    try
                    {
                        string path = item.Source(input.Root);
                        var bytes = File.ReadAllBytes(path);
                        if (bytes.LongLength != item.Size ||
                            TextureMappings.Stamp.Read(path) != new TextureMappings.Stamp(item.Size, item.ModifiedUtc))
                        {
                            errors[i] = "Original changed after scanning.";
                            return;
                        }
                        // 老 PNG 的兼容修正会修改内存副本，原件核验必须使用修正前的文件字节。
                        var hash = hashes[i] = SHA256.HashData(bytes);
                        if (frames.ContainsKey(hash)) return;
                        // 同批相同原图也只压一次。跨批次仅保留帧号和像素特征，不缓存整包纹理。
                        encoded[i] = pending.GetOrAdd(hash, key => new Lazy<EncodedImage>(
                            () => workers.Value!.Encode(bytes, token, out _, classify: true))).Value;
                    }
                    catch (BadImageException ex) { errors[i] = ex.Message; }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
                    {
                        errors[i] = ex.GetType().Name;
                    }
                });
                for (int i = 0; i < group.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = group[i];
                    if (errors[i] is string problem)
                        skipped.Add(new(item.Path, problem));
                    else
                    {
                        if (!frames.TryGetValue(hashes[i], out var stored))
                        {
                            var image = encoded[i];
                            writer ??= new BinWriter(newFile);
                            int frame = writer.AddFrame(image.Width, image.Height, image.Payload);
                            stored = (frame, image.Portrait, image.Corrected);
                            frames.Add(hashes[i], stored);
                        }
                        images.Add(new(item.Path, stored.Frame, item.Size, item.ModifiedUtc, stored.Pixels, hashes[i]));
                        if (stored.Corrected) corrected.Add(item.Path);
                    }
                    processed++;
                    if (timer.ElapsedMilliseconds >= 100 || processed == input.Files.Count)
                    {
                        progress?.Report(new(Phase.Encoding, processed, input.Files.Count, item.Path, skipped.Count));
                        timer.Restart();
                    }
                }
            }
            if (writer != null)
            {
                progress?.Report(new(Phase.Mapping, 0, 0, "", skipped.Count));
                var configs = new List<BinConfig>();
                var mappings = new List<BinMapping>();
                TextureMappings.ReadXml(input.Root, images, configs, mappings, token, input.Roots);
                var portraits = new bool[images.Count];
                foreach (var map in mappings)
                    if (ResourceKeys.IsPortrait(map.Resource)) portraits[map.Image] = true;
                for (int i = 0; i < images.Count; i++)
                {
                    var image = images[i];
                    var kind = portraits[i] ? PortraitClassifier.ForPath(image.Portrait, image.Path) : PortraitKind.Unknown;
                    if (kind != image.Portrait) images[i] = image with { Portrait = kind };
                }
                token.ThrowIfCancellationRequested();
                writer.Complete(images, configs, mappings);
            }
            return new(images.Count, skipped, corrected);
        }
        finally { writer?.Dispose(); }
    }

    private sealed class SourceComparer : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? left, byte[]? right) => left.AsSpan().SequenceEqual(right);
        public int GetHashCode(byte[] hash) => BitConverter.ToInt32(hash);
    }
}
