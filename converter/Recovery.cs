using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace FMTextureOptimizer.Converter;

internal static partial class PackManagement
{
    /// <summary>
    /// 校验图包依赖的原件。恢复时还要核实原件与索引一致，重新转换则允许玩家更新图片和 XML。
    /// </summary>
    internal static void RequireOriginals(string root, IBinSource source, CancellationToken token,
        IProgress<JobProgress>? progress = null, bool requireMatch = true, IReadOnlyDictionary<string, string>? roots = null)
    {
        root = Path.GetFullPath(root);
        var timer = Stopwatch.StartNew();
        int current = 0, total = source.Images.Count + source.Configs.Count;
        FileInfo Original(string relative)
        {
            if (roots == null) return new FileInfo(Path.GetFullPath(relative, root));
            int slash = relative.IndexOf('/');
            if (slash <= 0 || !roots.TryGetValue(relative[..slash], out string? directory))
                throw new MissingOriginalException(relative);
            return new FileInfo(Path.GetFullPath(relative[(slash + 1)..], directory));
        }

        void Report(string path)
        {
            if (++current < total && timer.ElapsedMilliseconds < 120) return;
            progress?.Report(new(requireMatch ? Phase.Restoring : Phase.CheckingOriginals, current, total, path));
            timer.Restart();
        }

        foreach (var config in source.Configs)
        {
            token.ThrowIfCancellationRequested();
            var file = Original(config.Path);
            // 部分早期无源图库没有对应的 XML，零长度只是映射占位，不能作为已备份的证据。
            if (!file.Exists || file.Length == 0 || requireMatch &&
                (file.Length != config.SourceSize || file.LastWriteTimeUtc.Ticks != config.ModifiedUtc))
                throw new MissingOriginalException(config.Path);
            Report(config.Path);
        }
        foreach (var image in source.Images)
        {
            token.ThrowIfCancellationRequested();
            var file = Original(image.Path);
            if (!file.Exists || file.Length == 0) throw new MissingOriginalException(image.Path);
            if (image.SourceHash != null)
            {
                using var original = file.OpenRead();
                if (original.Length == image.SourceSize && SHA256.HashData(original).AsSpan().SequenceEqual(image.SourceHash))
                {
                    Report(image.Path);
                    continue;
                }
                if (requireMatch) throw new MissingOriginalException(image.Path);
            }
            else if (requireMatch && image.SourceSize != 0 &&
                (file.Length != image.SourceSize || file.LastWriteTimeUtc.Ticks != image.ModifiedUtc))
                throw new MissingOriginalException(image.Path);

            // 1.x 没有原件摘要。保留原有解码检查，防止仅凭文件名就移除还在使用的包。
            try { PortraitEncoder.ValidateSource(File.ReadAllBytes(file.FullName)); }
            catch (BadImageException) { throw new MissingOriginalException(image.Path); }
            Report(image.Path);
        }
    }

    internal static (int Count, long Bytes) Restore(string root, CancellationToken token, IProgress<JobProgress>? progress = null) =>
        Restore(root, Installed(root, token).Where(pack => pack.Enabled).ToArray(), token, progress);

    /// <summary>仅移除当前根目录已确认的全部启用包。保留停用包、子目录的图包和用户的其他文件。</summary>
    internal static (int Count, long Bytes) Restore(string root, IReadOnlyList<PackInfo> packs,
        CancellationToken token, IProgress<JobProgress>? progress = null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (packs.Count == 0) throw new InvalidDataException($"No active texture packs: {root}");
        string[] directories = [PackLayout.Current.At(root), PackLayout.Legacy.At(root)];
        RequireSingleLayout(root);
        var parts = packs.SelectMany(p => p.Parts).ToArray();
        foreach (var pack in packs)
        {
            if (!pack.Enabled || !directories.Contains(pack.Directory, Names) ||
                (File.GetAttributes(pack.Directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Unexpected pack location: {pack.FilePath}");
            foreach (var part in pack.Parts)
            {
                if ((File.GetAttributes(part.Path) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException($"Cannot restore from a read-only or linked pack: {part.Path}");
            }
            using var source = pack.Open(token);
            if (source is LegacyBin old && (!old.Files.SequenceEqual(pack.Files, Names) ||
                old.Files.Any(file => Names.Equals(Path.GetFileName(file), "approved.tsv"))))
                throw new InvalidDataException($"Cannot remove a changed or supplemental legacy pack: {pack.FilePath}");
            Verify(source, token, progress, Phase.Restoring);
            RequireOriginals(root, source, token, progress);
        }

        // 确认后若又增加了活动包，原图将不会真正生效。提交前只复查文件清单，不重复解压。
        var expected = parts.Select(part => part.Path).Where(IsBin).ToHashSet(Names);
        var active = directories.Where(Directory.Exists).SelectMany(dir => Directory.EnumerateFiles(dir))
            .Where(path => path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase));
        if (!expected.SetEquals(active)) throw new IOException("Active packs changed. Rescan before restoring.");
        foreach (var pack in packs) pack.RequireCurrent();
        token.ThrowIfCancellationRequested();

        // 先同卷移出所有加载路径，任一文件被占用都能回滚。所有改名完成后才开始不可逆的清理。
        string suffix = "." + Guid.NewGuid().ToString("N") + ".old";
        var moves = parts.Select(part => (Source: part.Path, Target: part.Path + suffix)).ToArray();
        MoveAll(moves);
        foreach (var item in moves) File.Delete(item.Target);
        foreach (var directory in packs.Select(p => p.Directory).Distinct(Names))
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        return (packs.Sum(p => p.Count), packs.Sum(p => p.Bytes));
    }
}
