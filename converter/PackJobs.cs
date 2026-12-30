using System.IO;

namespace FMTextureOptimizer.Converter;

internal enum JobMode { Separate, New, Append, Merge, Migrate }

// Key 是命名和记住拆分意图的目录，Folders 才是扣除已拆出子树后的实际范围。
internal sealed record OutputGroup(string Key, string[] Folders);

// Folders 相对于扫描根目录。指定 Groups 时，Names 按组排列，否则按去掉重复子树后的选择顺序排列。
// Packs 按优先级从低到高排列，追加时只有一个旧包，新图片排在它后面。
internal sealed record JobRequest(JobMode Mode, string OutputDirectory, string? Name = null,
    Selection? Source = null, string[]? Folders = null, string[]? Packs = null, string[]? Names = null,
    bool Compact = false, string[]? Exclude = null, bool LowMemory = false,
    CompressionMode Compression = CompressionMode.Performance)
{
    internal OutputGroup[]? Groups { get; init; }
}

internal sealed record JobPlan(JobMode Mode, JobOutput[] Outputs, bool Compact, string[] Exclude, bool LowMemory = false,
    CompressionMode Compression = CompressionMode.Performance)
{
    internal JobStatus Status { get; } = new(Outputs);
}

internal sealed record JobOutput(string Destination, string[] Folders, string[] Packs, JobInput? Input,
    long EstimatedBytes, JobStamp? Previous)
{
    internal bool Replaces => Previous.HasValue;
    internal int Count => Input?.Count ?? 0;
    internal long SourceBytes => Input?.Bytes ?? 0;
    internal Selection? Source => Input?.Source;

    internal void CheckDestination()
    {
        if (JobStamp.Read(Destination) != Previous)
            throw new IOException($"Output changed after preview: {Destination}");
    }
}

internal readonly record struct JobStamp(long Length, long ModifiedUtc, long CreatedUtc)
{
    internal static JobStamp? Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            if (Directory.Exists(path)) throw new IOException($"Expected a file: {path}");
            return null;
        }
        return new(file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks);
    }
}

internal sealed record JobResult(string Destination, int Converted, int Preserved, long SourceBytes,
    long OutputBytes, List<Issue> Skipped, List<string> Normalized, MergeStats? Stats);

internal sealed class JobReplacementException(string file, Exception inner) : IOException(
    $"Originals unavailable for {file}. Choose another output file or merge into the existing BIN.", inner);

internal static class PackJobs
{
    internal static long InputBytes(IBinSource source) => source is LegacyBin legacy
        ? legacy.Files.Sum(file => new FileInfo(file).Length)
        : new FileInfo(source.FilePath).Length;

    internal static string DefaultName(Selection source, string folder)
    {
        string key = JobFolders.DirectoryOf(folder);
        string name = folder == "." ? Path.GetFileName(source.Root) :
            source.Roots?.ContainsKey(key) == true ? key.Replace('/', '-') : Path.GetFileName(key);
        return BinName(string.IsNullOrEmpty(name) ? "Main" : name);
    }

    internal static string[] DefaultNames(Selection source, OutputGroup[] groups)
    {
        var names = groups.Select(group => DefaultName(source, group.Key)).ToArray();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var repeated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
            if (!used.Add(name)) repeated.Add(name);
        used.ExceptWith(repeated);

        for (int i = 0; i < names.Length; i++)
        {
            if (!repeated.Contains(names[i])) continue;
            string key = groups[i].Key;
            string name = key == "." ? names[i] : BinName(key.Replace('/', '-'));
            // 连字符也可能原本就在目录名中。先保留无冲突的文件名，避免影响其他分支。
            string stem = Path.GetFileNameWithoutExtension(name);
            for (int n = 2; !used.Add(name); n++) name = $"{stem}-{n}.bin";
            names[i] = name;
        }
        return names;
    }

    private static string BinName(string name) =>
        NormalizeBinName(name) ?? throw new ArgumentException($"Invalid BIN file name: {name}");

    internal static string? NormalizeBinName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('\\') || name.Contains('/'))
            return null;
        return name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) ? name : name + ".bin";
    }

    /// <summary>空引用表示全选，按一级目录及根目录散图分组。显式选择保留原顺序，父目录覆盖子树。</summary>
    internal static string[] NormalizeFolders(Selection source, string[]? folders)
    {
        if (folders == null)
            return source.Groups.Where(g => g.TotalCount > 0 && (source.Roots?.ContainsKey(g.Key) ?? !g.Key.Contains('/')))
                .Select(g => g.Key).ToArray();

        var groups = source.Groups.ToDictionary(g => g.Key, StringComparer.OrdinalIgnoreCase);
        var names = JobFolders.Normalize(folders);
        for (int i = 0; i < names.Length; i++)
        {
            string folder = JobFolders.DirectoryOf(names[i]);
            bool direct = folder != names[i] || folder == ".";
            if (!groups.TryGetValue(folder, out var group) || (direct ? group.Count : group.TotalCount) == 0)
                throw new InvalidDataException($"Selected folder is missing or empty: {names[i]}");
            names[i] = group.Key + (folder != names[i] ? "/." : "");
        }
        return names;
    }

    /// <summary>返回所选图片，保持扫描时的相对路径、物理来源及文件顺序。</summary>
    internal static Selection Filter(Selection source, IReadOnlyList<string> folders) =>
        JobFolders.Assign(source, [folders], null)[0].Source;

    /// <summary>计算输入分组、输出路径及替换范围。即时清单可直接读取统计，首次访问 JobOutput.Source 才分派原图。</summary>
    internal static JobPlan Plan(JobRequest request)
    {
        string directory = Path.GetFullPath(request.OutputDirectory);
        var mode = request.Mode;
        var source = request.Source;
        string[] packs = request.Packs?.Select(Path.GetFullPath).ToArray() ?? [];
        bool convert = mode is JobMode.Separate or JobMode.New or JobMode.Append;
        if (convert != (source != null) ||
            (mode is JobMode.Append or JobMode.Migrate ? packs.Length != 1 :
             mode == JobMode.Merge ? packs.Length < 2 : packs.Length != 0))
            throw new ArgumentException("Invalid inputs for the selected output mode.");
        if (packs.Distinct(StringComparer.OrdinalIgnoreCase).Count() != packs.Length)
            throw new ArgumentException("The same input pack was selected twice.");
        if (mode != JobMode.Migrate && (request.Exclude != null || (!convert && request.Folders != null)))
            throw new ArgumentException("Only a single pack can be split by folder.");

        string[] folders = source == null ? JobFolders.Normalize(request.Folders ?? []) :
            NormalizeFolders(source, request.Folders);
        if (convert && folders.Length == 0) throw new InvalidOperationException("No supported images selected.");
        bool separate = mode == JobMode.Separate;
        if (!separate && (request.Groups != null || request.Names != null) || separate && request.Name != null)
            throw new ArgumentException("Output groups and per-group names require separate mode.");

        string[][] scopes = request.Groups?.Select(group => group.Folders).ToArray() ??
            (separate ? folders.Select(folder => new[] { folder }).ToArray() : [folders]);
        if (request.Names != null && request.Names.Length != scopes.Length)
            throw new ArgumentException("Supply one name per output group in separate mode.");
        var inputs = source == null ? null : JobFolders.Assign(source, scopes, request.Groups == null ? null : folders);

        long inputBytes = 0;
        foreach (string pack in packs)
        {
            if (mode == JobMode.Migrate && Directory.Exists(pack))
            {
                // 旧目录可以同时存放任意数量的 2.x 包，不能把它们算入迁移大小。
                string data = PackManagement.LegacyDataPath(pack) ??
                    throw new InvalidDataException($"No 1.x texture pack in {pack}.");
                inputBytes += new FileInfo(data).Length;
            }
            else inputBytes += new FileInfo(pack).Length;
        }

        var outputs = new List<JobOutput>();
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, int index)
        {
            string path = Path.Combine(directory, BinName(name));
            if (!destinations.Add(path))
                throw new ArgumentException($"Duplicate output name. Choose distinct names: {path}");
            if (mode == JobMode.Migrate && StringComparer.OrdinalIgnoreCase.Equals(path, packs[0]))
                throw new ArgumentException("Choose a different file for the selected part of a BIN.");
            var input = inputs?[index];
            if (input?.Count == 0) throw new InvalidDataException("No supported images in the selection.");
            outputs.Add(new(path, scopes[index], packs, input, inputBytes + (input?.Bytes ?? 0), JobStamp.Read(path)));
        }

        if (separate)
        {
            var names = request.Names ?? (request.Groups == null
                ? folders.Select(folder => DefaultName(source!, folder)).ToArray()
                : DefaultNames(source!, request.Groups));
            for (int i = 0; i < names.Length; i++) Add(names[i], i);
        }
        else
        {
            string name = request.Name ?? mode switch
            {
                JobMode.Append => Path.GetFileName(packs[0]),
                JobMode.Merge => "Merged.bin",
                JobMode.Migrate => "Migrated.bin",
                _ => "Main.bin"
            };
            Add(name, 0);
        }
        return new(mode, outputs.ToArray(), request.Compact, JobFolders.Normalize(request.Exclude ?? []),
            request.LowMemory, request.Compression);
    }

    /// <summary>编码新图并计算合并明细。在后台线程调用，返回的批次需在发布或取消后释放。</summary>
    internal static JobBatch Prepare(JobPlan plan, CancellationToken token, IProgress<JobProgress>? progress = null)
    {
        var batch = new JobBatch(plan.Status);
        try
        {
            batch.Prepare(plan, token, progress);
            return batch;
        }
        catch (Exception error)
        {
            plan.Status.Interrupted(error);
            batch.Dispose();
            throw;
        }
    }
}
