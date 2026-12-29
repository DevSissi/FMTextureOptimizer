using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FMTextureOptimizer.Converter;

internal enum Phase { Scanning, PriorPack, Encoding, Mapping, Verifying, Publishing, Restoring, CheckingOriginals, DeletingOriginals }
internal enum PackState { Absent, Protected, SourceFree, Available }
internal record JobProgress(Phase Phase, int Current, int Total, string Path = "", int Skipped = 0);
internal record Input(string Path, long Size, string Group, long ModifiedUtc, bool Linked);
internal record SourceGroup(string Key, int Count, long Bytes)
{
    internal string Title => Key == "." ? "本层图片" : Key;
}
internal record Selection(string Root, List<Input> Files, SourceGroup[] Groups, PackState State, PackLayout? Installed, string[] Children, Library? Gallery)
{
    internal long SourceSize => Files.Sum(item => item.Size);
    internal string Destination => PackLayout.Current.At(Root);
    internal string ActiveDirectory => (Installed ?? PackLayout.Current).At(Root);
    internal HashSet<string> ArchivedGroups { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    internal bool OriginalsMissing { get; init; }
    internal bool Portable { get; init; }
    internal bool CanRestore => State == PackState.Available && !OriginalsMissing && ArchivedGroups.Count == 0;

    internal Selection Filter(IReadOnlySet<string>? chosen)
    {
        if (chosen == null) return this;
        var groups = Groups.Where(g => chosen.Contains(g.Key)).ToArray();
        if (groups.Length != chosen.Count)
            throw new InvalidDataException("A selected folder is missing. Rescan the source folder.");
        return this with { Files = Files.Where(f => chosen.Contains(f.Group)).ToList(), Groups = groups };
    }
}

internal record Issue(string Path, string Error);
internal record Outcome(string Destination, int Converted, long SourceBytes, long OutputBytes,
    List<Issue> Skipped, List<string> Normalized, bool Published, string? RetainedPack = null, int Preserved = 0);
internal sealed class ForeignPackException(string directory, Exception? inner = null)
    : Exception($"Unrecognized texture pack: {directory}", inner);
internal sealed class PackConflictException(string root)
    : Exception($"Both new and legacy texture packs exist in {root}. Keep only one active pack.");
internal sealed class MissingOriginalException(string file) : Exception($"Original image or XML unavailable: {file}");
internal record Manifest(string Format, int Version, string Codec, int ImageCount, string[] Selection, bool Complete);

internal sealed record PackLayout(string Folder, string Data, string Mappings, string Format)
{
    internal static readonly PackLayout Current = new("FMTextureOptimizer", "textures.bin", "mappings.tsv", "FMTextureOptimizer");
    internal static readonly PackLayout Legacy = new("FacePackLab.cache", "data.bin", "maps.tsv", "FacePackLab");

    internal string At(string root) => Path.Combine(root, Folder);

    internal static PackLayout? Find(string root)
    {
        bool current = Path.Exists(Current.At(root)), legacy = Path.Exists(Legacy.At(root));
        if (current && legacy) throw new PackConflictException(root);
        return current ? Current : legacy ? Legacy : null;
    }

    internal bool IsOutput(string name) => name.Equals(Folder, StringComparison.OrdinalIgnoreCase);

    internal bool IsTemporary(string name) =>
        name.StartsWith(Folder + ".", StringComparison.OrdinalIgnoreCase) &&
        (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
         name.EndsWith(".old", StringComparison.OrdinalIgnoreCase));
}

// 仅替换经过校验的独立纹理包目录。原图、config.xml 和相对目录结构在整个过程中都是只读的。
internal static class Archive
{
    private const string Header = "path\twidth\theight\toffset\tlength";
    private const string IndexName = "index.tsv", ManifestName = "manifest.json";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static bool OutputDirectory(string name) =>
        PackLayout.Current.IsOutput(name) || PackLayout.Legacy.IsOutput(name);

    private static bool SkipDirectory(string name) =>
        OutputDirectory(name) || PackLayout.Current.IsTemporary(name) || PackLayout.Legacy.IsTemporary(name);

    internal static Selection Scan(string directory, CancellationToken token, IProgress<JobProgress>? progress = null)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        if (SkipDirectory(Path.GetFileName(root))) throw new ForeignPackException(root);
        var names = new List<Input>();
        var directories = new Dictionary<string, (int Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        var children = new List<string>();
        var clock = Stopwatch.StartNew();
        var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(DirectoryInfo folder, string group, bool linked)
        {
            token.ThrowIfCancellationRequested();
            // 文件夹联接可以指向实际图包，只有目标回到祖先时才会形成递归环。
            var target = folder.ResolveLinkTarget(true);
            linked |= target != null;
            var resolved = target?.FullName ?? folder.FullName;
            if (!ancestors.Add(resolved)) throw new IOException($"Directory cycle: {folder.FullName}");
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (entry is DirectoryInfo child)
                {
                    if (SkipDirectory(child.Name))
                    {
                        if (group != "." && OutputDirectory(child.Name))
                            children.Add(Path.GetRelativePath(root, folder.FullName));
                        continue;
                    }
                    string key = group == "." ? child.Name : group;
                    directories.TryAdd(key, default);
                    Visit(child, key, linked);
                }
                else if (entry is FileInfo file && TextureMappings.IsImage(file.Name))
                {
                    string path = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                    names.Add(new(path, file.Length, group, file.LastWriteTimeUtc.Ticks,
                        linked || (file.Attributes & FileAttributes.ReparsePoint) != 0));
                    var summary = directories.GetValueOrDefault(group);
                    directories[group] = (summary.Count + 1, summary.Bytes + file.Length);
                    if (clock.ElapsedMilliseconds >= 120)
                    {
                        progress?.Report(new(Phase.Scanning, names.Count, 0, path));
                        clock.Restart();
                    }
                }
            }
            ancestors.Remove(resolved);
        }

        Visit(new DirectoryInfo(root), ".", false);
        names.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        for (int i = 1; i < names.Count; i++)
            if (StringComparer.OrdinalIgnoreCase.Equals(names[i - 1].Path, names[i].Path))
                throw new InvalidDataException($"Case-insensitive path collision: {names[i].Path}");
        var groups = directories.Select(d => new SourceGroup(d.Key, d.Value.Count, d.Value.Bytes))
            .OrderBy(g => g.Key == ".").ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        children.Sort(StringComparer.OrdinalIgnoreCase);
        var layout = PackLayout.Find(root);
        Manifest? manifest = null;
        var state = layout == null ? PackState.Absent : Inspect(root, layout, out manifest);
        Library? gallery = null;
        var archived = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (manifest is { Version: 2 })
        {
            archived.UnionWith(manifest.Selection);
            archived.ExceptWith(groups.Where(g => g.Count > 0).Select(g => g.Key));
            if (names.Count == 0) state = PackState.SourceFree;
        }
        if (state == PackState.SourceFree)
        {
            gallery = Library.Open(root, layout!, token, manifest);
            if (gallery == null) state = PackState.Protected;
        }
        bool missing = state == PackState.SourceFree || archived.Count != 0 ||
            state == PackState.Available && !OriginalsPresent(root, layout!, names, token);
        return new(root, names, groups, state, layout, children.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), gallery)
            { ArchivedGroups = archived, OriginalsMissing = missing, Portable = manifest is { Version: 2 } };
    }

    // 扫描时只读轻量索引。即使同一目录中只少一张原图，也要停用整包恢复。
    private static bool OriginalsPresent(string root, PackLayout layout, List<Input> files, CancellationToken token)
    {
        var names = files.Where(f => f.Size > 0).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string folder = layout.At(root);
        foreach (string line in File.ReadLines(Path.Combine(folder, IndexName), Utf8).Skip(1))
        {
            token.ThrowIfCancellationRequested();
            int tab = line.IndexOf('\t');
            if (tab < 1 || !names.Contains(line[..tab])) return false;
        }
        string mappings = Path.Combine(folder, layout.Mappings);
        if (!File.Exists(mappings)) return true;
        foreach (string line in File.ReadLines(mappings, Utf8))
        {
            token.ThrowIfCancellationRequested();
            if (!line.StartsWith("xml\t", StringComparison.Ordinal) && !line.StartsWith("partial\t", StringComparison.Ordinal)) continue;
            var fields = line.Split('\t');
            if (fields.Length != 5 || Path.IsPathRooted(fields[1]) || fields[1].Contains(':') ||
                fields[1].Contains('\\') || fields[1].Split('/').Contains("..")) return false;
            var xml = new FileInfo(Path.Combine(root, fields[1]));
            if (!xml.Exists || xml.Length == 0) return false;
        }
        return true;
    }

    internal static Outcome Convert(Selection input, CancellationToken token, IProgress<JobProgress>? progress,
                                    Func<List<Issue>, bool> acceptPartial)
    {
        string target = input.Destination;
        var previous = input.Installed;
        if (input.State is PackState.Protected or PackState.SourceFree) throw new ForeignPackException(input.ActiveDirectory);
        if (input.Files.Count == 0) throw new InvalidOperationException("No supported images found.");
        TextureMappings? previousMaps = null;
        if (previous != null)
        {
            try
            {
                previousMaps = Verify(input.ActiveDirectory, previous, token, progress, Phase.PriorPack,
                    requireOriginals: true, keep: input.ArchivedGroups).Maps;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException)
            {
                throw new ForeignPackException(input.ActiveDirectory, ex);
            }
        }

        string batch = target + "." + Guid.NewGuid().ToString("N");
        string staging = batch + ".tmp";
        var skipped = new List<Issue>();
        var corrected = new List<string>();
        Directory.CreateDirectory(staging);
        try
        {
            var archived = Write(input, staging, skipped, corrected, token, progress);
            int count = input.Files.Count - skipped.Count;
            if (count == 0)
                return new(target, 0, input.SourceSize, 0, skipped, corrected, false);
            progress?.Report(new(Phase.Mapping, 0, 0, "", skipped.Count));
            var preserved = previousMaps?.Configurations.Where(pair =>
                input.ArchivedGroups.Contains(Group(input.Root, pair.Key)) ||
                pair.Value.Rows.Any(row => archived.Contains(row.Source)))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            if (preserved != null && preserved.Values.Any(group => group.Rows.Any(row => !archived.Contains(row.Source))))
                throw new MissingOriginalException("Shared configuration refers to both archived and available images.");
            MappingBuilder.Write(input.Root, staging, token, input.Files, preserved, archived);
            int total = count + archived.Count;
            // 整个目录都是坏图时没有可保留的压缩帧，不能在下次扫描时把它误判成无原图目录。
            var excluded = skipped.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var groups = input.Files.Where(item => !excluded.Contains(item.Path)).Select(item => item.Group)
                .Concat(input.ArchivedGroups).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var manifest = new Manifest(PackLayout.Current.Format, 2, "bc3zstd", total, groups, true);
            File.WriteAllText(Path.Combine(staging, ManifestName), JsonSerializer.Serialize(manifest, Json), Utf8);
            var verified = Verify(staging, PackLayout.Current, token, progress, Phase.Verifying, total);
            if (verified.Count != total) throw new InvalidDataException("Archive record count mismatch.");
            token.ThrowIfCancellationRequested();
            if (previous != null && skipped.Count != 0 && !acceptPartial(skipped))
                return new(target, count, input.SourceSize, verified.Bytes, skipped, corrected, false);
            token.ThrowIfCancellationRequested();
            progress?.Report(new(Phase.Publishing, count, count, "", skipped.Count));
            string? retained = Publish(input, staging, batch + ".old");
            return new(target, count, input.SourceSize, verified.Bytes, skipped, corrected, true, retained, archived.Count);
        }
        finally
        {
            if (Directory.Exists(staging)) RemoveGenerated(staging, PackLayout.Current);
        }
    }

    private static string Group(string root, string source)
    {
        string name = Path.GetRelativePath(root, source);
        int pos = name.IndexOf(Path.DirectorySeparatorChar);
        return pos < 0 ? "." : name[..pos];
    }

    private static HashSet<string> Write(Selection input, string staging, List<Issue> skipped, List<string> corrected,
                              CancellationToken token, IProgress<JobProgress>? progress)
    {
        int jobs = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
        using var workers = new ThreadLocal<PortraitEncoder>(() => new PortraitEncoder());
        var options = new ParallelOptions { MaxDegreeOfParallelism = jobs, CancellationToken = token };
        using var data = new FileStream(Path.Combine(staging, PackLayout.Current.Data), FileMode.CreateNew, FileAccess.Write);
        using var index = new StreamWriter(Path.Combine(staging, IndexName), false, Utf8);
        index.WriteLine(Header);
        var archived = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (input.ArchivedGroups.Count > 0)
        {
            // 已经没有任何原图的整组只能原样保留。直接复制压缩帧，避免再次有损编码。
            using var old = File.OpenRead(Path.Combine(input.ActiveDirectory, input.Installed!.Data));
            byte[] buffer = [];
            foreach (string line in File.ReadLines(Path.Combine(input.ActiveDirectory, IndexName)).Skip(1))
            {
                token.ThrowIfCancellationRequested();
                var fields = line.Split('\t');
                string path = Path.GetFullPath(fields[0], input.Root);
                if (!input.ArchivedGroups.Contains(Group(input.Root, path))) continue;
                archived.Add(path);
                old.Position = long.Parse(fields[3], CultureInfo.InvariantCulture);
                int length = int.Parse(fields[4], CultureInfo.InvariantCulture);
                if (length > buffer.Length) buffer = new byte[length];
                old.ReadExactly(buffer.AsSpan(0, length));
                fields[3] = data.Position.ToString(CultureInfo.InvariantCulture);
                index.WriteLine(string.Join('\t', fields));
                data.Write(buffer, 0, length);
            }
        }
        var timer = Stopwatch.StartNew();
        int processed = 0;
        // 每个小批次并行压图，按排序后的路径顺序写入。写盘失败由整次操作处理。
        foreach (var group in input.Files.Chunk(jobs * 2))
        {
            var encoded = new EncodedImage[group.Length];
            var errors = new string?[group.Length];
            Parallel.For(0, group.Length, options, i =>
            {
                string path = group[i].Path;
                try
                {
                    var bytes = File.ReadAllBytes(Path.Combine(input.Root, path));
                    encoded[i] = workers.Value!.Encode(bytes, token);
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
                string path = group[i].Path;
                if (errors[i] is string problem)
                    skipped.Add(new(path, problem));
                else
                {
                    var image = encoded[i];
                    index.WriteLine(FormattableString.Invariant(
                        $"{path}\t{image.Width}\t{image.Height}\t{data.Position}\t{image.Payload.Length}"));
                    data.Write(image.Payload);
                    if (image.Corrected) corrected.Add(path);
                }
                processed++;
                if (timer.ElapsedMilliseconds >= 100 || processed == input.Files.Count)
                {
                    progress?.Report(new(Phase.Encoding, processed, input.Files.Count, path, skipped.Count));
                    timer.Restart();
                }
            }
        }
        return archived;
    }

    internal static (int Count, long Bytes) VerifyInstalled(string directory, CancellationToken token)
    {
        string root = Path.GetFullPath(directory);
        var layout = PackLayout.Find(root) ?? throw new ForeignPackException(root);
        var result = Verify(layout.At(root), layout, token);
        return (result.Count, result.Bytes);
    }

    internal static TextureMappings VerifyForRemoval(Selection selection, CancellationToken token, IProgress<JobProgress> progress)
    {
        string folder = selection.ActiveDirectory;
        if (selection.State != PackState.Available || !selection.Portable ||
            PackLayout.Find(selection.Root) != PackLayout.Current)
            throw new ForeignPackException(folder);
        var verified = Verify(folder, PackLayout.Current, token, progress, Phase.CheckingOriginals);
        if (verified.Maps is not { Portable: true }) throw new ForeignPackException(folder);
        return verified.Maps;
    }

    private static (int Count, long Bytes, TextureMappings? Maps) Verify(string folder, PackLayout layout, CancellationToken token,
        IProgress<JobProgress>? progress = null, Phase phase = Phase.Verifying, int expected = 0,
        bool requireOriginals = false, HashSet<string>? keep = null)
    {
        var manifest = RequireKnownFiles(folder, layout);
        string root = Directory.GetParent(folder)!.FullName;
        if (expected == 0 && manifest != null) expected = manifest.ImageCount;
        string map = Path.Combine(folder, IndexName);
        using var index = new StreamReader(map, Utf8, false);
        using var data = File.OpenRead(Path.Combine(folder, layout.Data));
        if (index.ReadLine() != Header) throw new InvalidDataException("Unknown texture index header.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byte[] frame = [], decoded = [];
        var timer = Stopwatch.StartNew();
        while (index.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            var cols = line.Split('\t');
            if (cols.Length != 5 || Path.IsPathRooted(cols[0]) || cols[0].Contains('\\') || cols[0].Contains(':') ||
                !TextureMappings.IsImage(cols[0]) ||
                cols[0].Split('/').Any(x => x is "" or ".." or ".") || !names.Add(cols[0]) ||
                !int.TryParse(cols[1], NumberStyles.None, CultureInfo.InvariantCulture, out int w) ||
                !int.TryParse(cols[2], NumberStyles.None, CultureInfo.InvariantCulture, out int h) ||
                !long.TryParse(cols[3], NumberStyles.None, CultureInfo.InvariantCulture, out long offset) ||
                !int.TryParse(cols[4], NumberStyles.None, CultureInfo.InvariantCulture, out int length) ||
                offset != data.Position || length <= 0 || length > data.Length - offset)
                throw new InvalidDataException($"Invalid texture entry at line {names.Count + 1}.");
            int size = PortraitEncoder.ChainLength(w, h);
            if (requireOriginals && keep?.Contains(Group(root, Path.Combine(root, cols[0]))) != true)
            {
                var original = new FileInfo(Path.Combine(root, cols[0]));
                if (!original.Exists || original.Length == 0)
                    throw new MissingOriginalException(cols[0]);
                if (phase == Phase.Restoring)
                {
                    try
                    {
                        PortraitEncoder.ValidateSource(File.ReadAllBytes(original.FullName));
                    }
                    catch (BadImageException) { throw new MissingOriginalException(cols[0]); }
                }
            }
            if (frame.Length < length) frame = new byte[length];
            if (decoded.Length < size) decoded = new byte[size];
            data.ReadExactly(frame.AsSpan(0, length));
            Zstd.Decompress(frame, length, decoded, size);
            if (timer.ElapsedMilliseconds >= 120)
            {
                progress?.Report(new(phase, names.Count, expected, cols[0]));
                timer.Restart();
            }
        }
        if (names.Count == 0 || data.Position != data.Length)
            throw new InvalidDataException("Empty texture pack or unindexed data.");
        long bytes = data.Length + new FileInfo(map).Length;
        TextureMappings? maps = null;
        if (manifest != null)
        {
            if (manifest.ImageCount != names.Count) throw new InvalidDataException("Manifest count mismatch.");
            maps = TextureMappings.Load(root, folder, manifest.Version, names.Count,
                path => names.Contains(Path.GetRelativePath(root, path).Replace('\\', '/')) ? path : null!, token);
            if (requireOriginals)
            {
                foreach (var (config, _) in maps.Configurations)
                {
                    if (keep?.Contains(Group(root, config)) == true) continue;
                    var original = new FileInfo(config);
                    if (!original.Exists || original.Length == 0)
                        throw new MissingOriginalException(Path.GetRelativePath(root, config));
                }
            }
            bytes += new FileInfo(Path.Combine(folder, ManifestName)).Length + new FileInfo(Path.Combine(folder, layout.Mappings)).Length;
        }
        return (names.Count, bytes, maps);
    }

    private static PackState Inspect(string root, PackLayout layout, out Manifest? manifest)
    {
        manifest = null;
        string target = layout.At(root);
        if (!Directory.Exists(target)) return PackState.Protected;
        if (File.Exists(Path.Combine(target, "approved.tsv"))) return PackState.SourceFree;
        try { manifest = RequireKnownFiles(target, layout); }
        catch (Exception e) when (e is ForeignPackException or IOException or UnauthorizedAccessException)
        {
            return PackState.Protected;
        }
        return PackState.Available;
    }

    private static Manifest? RequireKnownFiles(string folder, PackLayout layout)
    {
        var info = new DirectoryInfo(folder);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new ForeignPackException(folder);
        var files = info.GetFileSystemInfos();
        // 旧版只有这两个文件。含 approved.tsv 的无源图库及用户添加的文件绝不能当作临时纹理包。
        if (files.Any(f => f is not FileInfo || (f.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new ForeignPackException(folder);
        var set = files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        if (layout == PackLayout.Legacy && set.SetEquals([layout.Data, IndexName]))
        {
            using var map = File.OpenText(Path.Combine(folder, IndexName));
            if (map.ReadLine() != Header) throw new ForeignPackException(folder);
            return null;
        }
        if (!set.SetEquals([layout.Data, IndexName, layout.Mappings, ManifestName])) throw new ForeignPackException(folder);
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(folder, ManifestName)), Json); }
        catch (JsonException ex) { throw new ForeignPackException(folder, ex); }
        if (manifest?.Format != layout.Format || manifest is not { Codec: "bc3zstd", Version: 1 or 2, Complete: true, ImageCount: > 0, Selection.Length: > 0 })
            throw new ForeignPackException(folder);
        return manifest;
    }

    internal static (int Count, long Bytes, string? RetainedPack) Restore(
        string root, CancellationToken token, IProgress<JobProgress>? progress = null, PackLayout? expected = null)
    {
        root = Path.GetFullPath(root);
        var layout = PackLayout.Find(root) ?? throw new ForeignPackException(root);
        if (expected != null && expected != layout) throw new ForeignPackException(root);
        string target = layout.At(root);
        var result = Verify(target, layout, token, progress, Phase.Restoring, requireOriginals: true);
        token.ThrowIfCancellationRequested();
        if (PackLayout.Find(root) != layout) throw new ForeignPackException(root);
        RequireKnownFiles(target, layout);
        string old = target + "." + Guid.NewGuid().ToString("N") + ".old";
        Directory.Move(target, old);
        return (result.Count, result.Bytes, Retire(old, layout));
    }

    private static string? Publish(Selection input, string staging, string old)
    {
        // 只保留一个生效目录。旧版包先同卷改名，发布失败仍按原来的目录名复位。
        var previous = input.Installed;
        if (PackLayout.Find(input.Root) != previous) throw new ForeignPackException(input.Root);
        if (previous != null)
        {
            RequireKnownFiles(input.ActiveDirectory, previous);
            Directory.Move(input.ActiveDirectory, old);
        }
        try { Directory.Move(staging, input.Destination); }
        catch
        {
            if (previous != null) Directory.Move(old, input.ActiveDirectory);
            throw;
        }
        return previous == null ? null : Retire(old, previous);
    }

    private static string? Retire(string old, PackLayout layout)
    {
        try { RemoveGenerated(old, layout); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return old; }
        return null;
    }

    private static void RemoveGenerated(string folder, PackLayout layout)
    {
        File.Delete(Path.Combine(folder, ManifestName));
        File.Delete(Path.Combine(folder, layout.Mappings));
        File.Delete(Path.Combine(folder, IndexName));
        File.Delete(Path.Combine(folder, layout.Data));
        Directory.Delete(folder);
    }
}
