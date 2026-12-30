using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace FMTextureOptimizer.Converter;

internal enum Phase { Scanning, PriorPack, Encoding, Mapping, Indexing, Merging, Verifying, Publishing, Restoring, CheckingOriginals, DeletingOriginals }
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
    internal static EncodeResult Encode(Selection input, Func<BinWriter> createWriter, CancellationToken token,
        IProgress<JobProgress>? progress = null, bool lowMemory = false,
        CompressionMode compression = CompressionMode.Performance)
    {
        token.ThrowIfCancellationRequested();
        var skipped = new List<Issue>();
        var corrected = new List<string>();
        var images = new List<BinImage>(input.Files.Count);
        BinWriter? writer = null;
        try
        {
            progress?.Report(new(Phase.Encoding, 0, input.Files.Count, input.Root));
            // 编码器、去重表和最后一批压缩数据只参与写帧，整理映射时即可回收。
            EncodeFrames(input, () => writer ??= createWriter(), images, skipped, corrected, lowMemory,
                compression, token, progress);
            if (writer != null)
            {
                progress?.Report(new(Phase.Mapping, input.Files.Count, 0, input.Root, skipped.Count));
                var configs = new List<BinConfig>();
                var mappings = TextureMappings.ReadForConversion(input.Root, images, configs, token, input.Roots, lowMemory);
                token.ThrowIfCancellationRequested();
                progress?.Report(new(Phase.Indexing, input.Files.Count, 0, input.Root, skipped.Count));
                writer.Complete(images, configs, mappings, token);
            }
            return new(images.Count, skipped, corrected);
        }
        finally { writer?.Dispose(); }
    }

    private static void EncodeFrames(Selection input, Func<BinWriter> writer, List<BinImage> images,
        List<Issue> skipped, List<string> corrected, bool lowMemory, CompressionMode compression,
        CancellationToken token, IProgress<JobProgress>? progress)
    {
        int jobs = lowMemory ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        var options = new ParallelOptions { MaxDegreeOfParallelism = jobs, CancellationToken = token };
        var workers = new PortraitEncoder?[jobs];
        var batch = new ImageWork[jobs];
        var frames = new Dictionary<byte[], (int Frame, PortraitKind Pixels, bool Corrected)>(new SourceComparer());
        var pending = new Dictionary<byte[], ImageWork>(jobs, frames.Comparer);
        var timer = Stopwatch.StartNew();
        long budget = 0, nextSample = 0;
        int processed = 0;
        while (processed < input.Files.Count)
        {
            token.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= nextSample)
            {
                budget = ImageWork.Budget();
                nextSample = Environment.TickCount64 + 250;
            }

            // 文件大小仅用于限制预读的原件字节。拿到文件头后再按像素决定同时解码的数量。
            int count = 0;
            long bytes = 0;
            while (count < jobs && processed + count < input.Files.Count)
            {
                long size = input.Files[processed + count].Size;
                if (count > 0 && size > budget / 4 - bytes) break;
                bytes += size;
                count++;
            }
            void Read(int i) => batch[i] = new ImageWork(input.Files[processed + i], input.Root, processed, compression);
            if (count == 1) Read(0);
            else Parallel.For(0, count, options, Read);
            pending.Clear();
            for (int i = 0; i < count; i++)
            {
                var work = batch[i];
                if (work.Error != null) continue;
                if (frames.ContainsKey(work.Hash)) work.Bytes = null;
                else if (!pending.TryAdd(work.Hash, work))
                {
                    work.Duplicate = pending[work.Hash];
                    work.Bytes = null;
                }
            }

            for (int start = 0; start < count;)
            {
                long remaining = budget - bytes;
                int end = start;
                // 每组结果写完才开始下一组。即使单图超过估算预算，也允许它独占一组。
                while (end < count)
                {
                    long cost = batch[end].EstimatedBytes;
                    if (end > start && cost > remaining) break;
                    remaining -= cost;
                    end++;
                }
                void EncodeOne(int i) => batch[i].Encode(ref workers[i], budget / jobs, token, processed);
                if (end == start + 1) EncodeOne(start);
                else Parallel.For(start, end, options, EncodeOne);
                for (int i = start; i < end; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = input.Files[processed];
                    var work = batch[i].Duplicate ?? batch[i];
                    if (work.Error is string problem)
                        skipped.Add(new(item.Path, problem));
                    else
                    {
                        if (!frames.TryGetValue(work.Hash, out var stored))
                        {
                            var image = work.Encoded;
                            int frame = writer().AddFrame(image.Width, image.Height, image.Payload, image.Codec);
                            stored = (frame, image.Portrait, image.Corrected);
                            frames.Add(work.Hash, stored);
                            work.Encoded = default;
                        }
                        images.Add(new(item.Path, stored.Frame, item.Size, item.ModifiedUtc, stored.Pixels, work.Hash));
                        if (stored.Corrected) corrected.Add(item.Path);
                    }
                    processed++;
                    if (timer.ElapsedMilliseconds >= 100 || processed == input.Files.Count)
                    {
                        progress?.Report(new(Phase.Encoding, processed, input.Files.Count, item.Path, skipped.Count));
                        timer.Restart();
                    }
                }
                start = end;
            }
        }
    }

    private sealed class SourceComparer : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? left, byte[]? right) => left.AsSpan().SequenceEqual(right);
        public int GetHashCode(byte[] hash) => BitConverter.ToInt32(hash);
    }
}
