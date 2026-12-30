using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace FMTextureOptimizer.Converter;

internal sealed class PackConflictException(string root) :
    IOException($"Both FMTextureOptimizer and FacePackLab.cache exist. Keep one active directory: {root}");

// 清单只保留索引统计与当时的文件属性。用户可能在确认期间替换包，动手前需重新核对。
internal sealed record PackInfo(string FilePath, bool Enabled, bool Legacy, int Count, string? Error,
    IReadOnlyList<PackPart> Parts)
{
    internal int? BinVersion { get; init; }
    internal FrameCodec? SingleCodec { get; init; }
    internal string Name => Legacy ? Path.GetFileName(Directory) + " (1.x)" :
        Path.GetFileName(Enabled ? FilePath : Path.ChangeExtension(FilePath, null));
    internal string Directory => Legacy && Enabled ? FilePath : Path.GetDirectoryName(FilePath)!;
    internal bool Valid => Error == null;
    internal long Bytes => Parts.Sum(part => part.Stamp.Length);
    internal IReadOnlyList<string> Files => Parts.Select(part => part.Path).ToArray();

    internal void RequireCurrent()
    {
        if (!Valid) throw new InvalidDataException($"{FilePath}: {Error}");
        foreach (var part in Parts)
            if (PackPart.Read(part.Path) != part)
                throw new IOException($"Texture pack changed. Rescan before continuing: {part.Path}");
    }

    internal IBinSource Open(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireCurrent();
        return Legacy ? PackManagement.OpenLegacy(FilePath, token) : BinFile.Open(FilePath);
    }
}

internal readonly record struct PackPart(string Path, JobStamp Stamp)
{
    internal static PackPart Read(string path) => new(path, JobStamp.Read(path) ?? throw new FileNotFoundException(path));
}

internal static partial class PackManagement
{
    private const string Disabled = ".disabled";
    private const string DisabledFolder = "Disabled";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    /// <summary>读取当前层级的已安装图包。旧版四件套保持独立，不将其中的数据文件再次列为单文件包。</summary>
    internal static PackInfo[] Installed(string root, CancellationToken token)
    {
        string current = PackLayout.Current.At(root);
        return List(Path.Exists(current) ? current : PackLayout.Legacy.At(root), token);
    }

    // 同级旧目录可能在移除新版后重新生效。只读浏览跟随游戏优先级，删除前必须明确归属。
    internal static void RequireSingleLayout(string root, string? output = null)
    {
        string current = PackLayout.Current.At(root), legacy = PackLayout.Legacy.At(root);
        if (output != null)
        {
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
            if (!Names.Equals(path, current) && !Names.Equals(path, legacy)) return;
        }
        if (Path.Exists(current) && Path.Exists(legacy)) throw new PackConflictException(root);
    }

    internal static PackInfo[] List(string directory, CancellationToken token)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(directory)) return [];
        var packs = new List<PackInfo>();
        string disabled = Path.Combine(directory, DisabledFolder);
        string? data = LegacyDataPath(directory);
        if (data != null) packs.Add(Inspect(directory, token));
        if (LegacyDataPath(disabled) != null) packs.Add(Inspect(disabled, token));
        foreach (string path in Directory.EnumerateFiles(directory).Where(IsBin).Order(BinOrderComparer))
        {
            if (!Names.Equals(data, path)) packs.Add(Inspect(path, token));
        }
        return packs.ToArray();
    }

    private static readonly IComparer<string> BinOrderComparer = Comparer<string>.Create(BinOrder.Compare);
    private static bool IsBin(string path) => path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".bin" + Disabled, StringComparison.OrdinalIgnoreCase);

    private static bool IsDisabledFolder(string directory) => Names.Equals(Path.GetFileName(directory), DisabledFolder);

    internal static LegacyBin OpenLegacy(string directory, CancellationToken token)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string? parent = Path.GetDirectoryName(directory);
        return LegacyBin.Open(directory, token, IsDisabledFolder(directory) ? Path.GetDirectoryName(parent) : parent);
    }

    internal static string? LegacyDataPath(string directory)
    {
        if (!File.Exists(Path.Combine(directory, "index.tsv"))) return null;
        foreach (string name in new[] { PackLayout.Current.Data, PackLayout.Legacy.Data })
        {
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) continue;
            try { if (!BinHeader.MatchesMagic(path)) return path; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return path; }
        }
        return null;
    }

    /// <summary>只打开索引。损坏的文件以独立的错误项显示，其他图包仍可管理。</summary>
    internal static PackInfo Inspect(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        bool legacy = Directory.Exists(path);
        bool enabled = legacy ? !IsDisabledFolder(path) :
            !path.EndsWith(Disabled, StringComparison.OrdinalIgnoreCase);
        var info = new PackInfo(path, enabled, legacy, 0, null, []);
        try
        {
            if (!legacy)
            {
                if (!IsBin(path)) throw new InvalidDataException("Expected a .bin or .bin.disabled file.");
                var (header, codec) = BinFile.Inspect(path, token);
                return info with { Count = header.Images, Parts = [PackPart.Read(path)],
                    BinVersion = header.Version, SingleCodec = codec };
            }
            using var old = OpenLegacy(path, token);
            return info with { Count = old.Images.Count, Parts = old.Files.Select(PackPart.Read).ToArray(),
                SingleCodec = FrameCodec.Bc3Zstd };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or FormatException or OverflowException or KeyNotFoundException or
            InvalidOperationException or ArgumentException)
        {
            return info with { Error = ex.Message };
        }
    }

    internal static (int Count, long Bytes) Verify(string path, CancellationToken token, IProgress<JobProgress>? progress = null)
    {
        path = Path.GetFullPath(path);
        if (!Directory.Exists(path)) return Verify(Inspect(path, token), token, progress);
        var packs = Installed(path, token);
        if (packs.Length == 0) packs = List(path, token);
        var enabled = packs.Where(pack => pack.Enabled).ToArray();
        if (enabled.Length == 0) throw new InvalidDataException($"No active texture packs: {path}");
        foreach (var pack in enabled) Verify(pack, token, progress);
        return (enabled.Sum(p => p.Count), enabled.Sum(p => p.Bytes));
    }

    internal static (int Count, long Bytes) Verify(PackInfo pack, CancellationToken token, IProgress<JobProgress>? progress = null)
    {
        if (!pack.Legacy)
        {
            token.ThrowIfCancellationRequested();
            pack.RequireCurrent();
            return VerifyStaged(pack.FilePath, token, progress);
        }
        using var source = pack.Open(token);
        return Verify(source, token, progress);
    }

    internal static (int Count, long Bytes) VerifyStaged(string path, CancellationToken token,
        IProgress<JobProgress>? progress, string? destination = null) =>
        BinFile.VerifyContents(path, token, VerificationProgress(destination ?? path, progress, Phase.Verifying));

    internal static (int Count, long Bytes) Verify(IBinSource source, CancellationToken token,
        IProgress<JobProgress>? progress = null, Phase phase = Phase.Verifying)
    {
        source.Verify(token, VerificationProgress(source.FilePath, progress, phase));
        return (source.Images.Count, PackJobs.InputBytes(source));
    }

    private static Action<int, int> VerificationProgress(string path, IProgress<JobProgress>? progress, Phase phase)
    {
        var timer = Stopwatch.StartNew();
        return (current, total) =>
        {
            if (current < total && timer.ElapsedMilliseconds < 120) return;
            progress?.Report(new(phase, current, total, path));
            timer.Restart();
        };
    }

    /// <summary>停用不释放磁盘空间。启用时遇到同名文件会停止，保留两份图包。</summary>
    internal static string SetEnabled(PackInfo pack, bool enabled)
    {
        pack.RequireCurrent();
        if (enabled == pack.Enabled) return pack.FilePath;
        if (!pack.Legacy)
        {
            string target = enabled ? pack.FilePath[..^Disabled.Length] : pack.FilePath + Disabled;
            File.Move(pack.FilePath, target);
            return target;
        }
        string folder = enabled ? pack.Directory : Path.Combine(pack.Directory, DisabledFolder);
        EnsureFolder(folder);
        MoveAll(pack.Files.Select(path => (path, Path.Combine(folder, Path.GetFileName(path)))).ToArray());
        return folder;
    }

    /// <summary>移出加载范围，返回取回位置。移除补充包时不改动主包。</summary>
    internal static string Remove(PackInfo pack)
    {
        pack.RequireCurrent();
        string folder = Path.Combine(pack.Directory, "Removed");
        EnsureFolder(folder);
        if (pack.Legacy)
        {
            folder = Path.Combine(folder, $"1.x-{Guid.NewGuid():N}");
            EnsureFolder(folder);
            MoveAll(pack.Files.Select(path => (path, Path.Combine(folder, Path.GetFileName(path) + ".removed"))).ToArray());
            return folder;
        }
        string destination = Path.Combine(folder, pack.Name + ".removed");
        if (Path.Exists(destination)) destination = Path.Combine(folder, $"{Guid.NewGuid():N}-{pack.Name}.removed");
        File.Move(pack.FilePath, destination);
        return destination;
    }

    internal static string? RetrievalTarget(string path)
    {
        string? folder = Path.GetDirectoryName(path);
        if (!Names.Equals(Path.GetFileName(folder), "Removed") ||
            !path.EndsWith(".bin.removed", StringComparison.OrdinalIgnoreCase)) return null;
        // 同名移出时会加随机前缀，不能猜测原名。1.x 的数据文件必须与索引一起手动移回。
        return Path.Combine(Path.GetDirectoryName(folder!)!, Path.GetFileNameWithoutExtension(path));
    }

    internal static void Retrieve(PackPart part, CancellationToken token, IProgress<JobProgress>? progress)
    {
        string target = RetrievalTarget(part.Path) ?? throw new InvalidDataException("Expected a removed BIN file.");
        VerifyStaged(part.Path, token, progress);
        token.ThrowIfCancellationRequested();
        if (PackPart.Read(part.Path) != part) throw new IOException($"Removed pack changed: {part.Path}");
        File.Move(part.Path, target);
    }

    private static void EnsureFolder(string path)
    {
        if ((Directory.CreateDirectory(path).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Unexpected directory link: {path}");
    }

    // 旧索引和数据必须同进同退。同卷改名后，任一项失败都按相反顺序复位，决不覆盖冲突项。
    private static void MoveAll((string Source, string Target)[] moves)
    {
        int moved = 0;
        try
        {
            for (; moved < moves.Length; moved++)
                File.Move(moves[moved].Source, moves[moved].Target);
        }
        catch
        {
            while (moved > 0)
            {
                var item = moves[--moved];
                File.Move(item.Target, item.Source);
            }
            throw;
        }
    }
}
