using System.Diagnostics;
using System.IO;

namespace FMTextureOptimizer.Converter;

// 仅由独立的删除按钮创建。核对、确认和删除期间持有只读句柄，避免另一进程替换已核验的包。
internal sealed class OriginalImages : IDisposable
{
    private readonly List<FileStream> held = [];
    private readonly List<Input> candidates = [];
    internal int Count => candidates.Count;
    internal long Bytes => candidates.Sum(item => item.Size);
    internal int Deleted { get; private set; }
    internal string[] Groups => candidates.GroupBy(item => item.Group, StringComparer.OrdinalIgnoreCase)
        .Select(group => $"{(group.Key == "." ? "本层图片" : group.Key)}   {group.Count():N0} 张").ToArray();

    internal void Prepare(Selection input, CancellationToken token, IProgress<JobProgress> progress)
    {
        foreach (var name in new[] { "manifest.json", "index.tsv", "textures.bin", "mappings.tsv" })
            held.Add(File.OpenRead(Path.Combine(input.ActiveDirectory, name)));

        var maps = Archive.VerifyForRemoval(input, token, progress);
        string[] children = input.Children.Select(path => path.Replace('\\', '/') + "/").ToArray();
        foreach (var item in input.Files)
        {
            token.ThrowIfCancellationRequested();
            if (item.Linked || children.Any(prefix => item.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
            string source = Path.GetFullPath(item.Path, input.Root);
            if (maps.MatchesOriginal(source, new(item.Size, item.ModifiedUtc)) && Unchanged(source, item))
                candidates.Add(item);
        }
    }

    private static bool Unchanged(string path, Input item)
    {
        var file = new FileInfo(path);
        return file.Exists && (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) == 0 &&
            file.Length == item.Size && file.LastWriteTimeUtc.Ticks == item.ModifiedUtc;
    }

    // 删除目标只来自界面勾选范围内实际扫描到的图片。确认期间可能有人替换文件或把目录改成联接。
    private static bool CanDelete(string root, string path, Input item)
    {
        if (!TextureMappings.IsImage(item.Path) || !Unchanged(path, item)) return false;
        for (var folder = Directory.GetParent(path); folder != null; folder = folder.Parent)
        {
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if (string.Equals(folder.FullName, root, StringComparison.OrdinalIgnoreCase)) return true;
            if (Directory.Exists(PackLayout.Current.At(folder.FullName)) ||
                Directory.Exists(PackLayout.Legacy.At(folder.FullName))) return false;
        }
        return false;
    }

    internal List<string> DeleteConfirmed(string root, CancellationToken token, IProgress<JobProgress> progress)
    {
        var skipped = new List<string>();
        var timer = Stopwatch.StartNew();
        foreach (var item in candidates)
        {
            if (token.IsCancellationRequested) break;
            string path = Path.GetFullPath(item.Path, root);
            try
            {
                if (CanDelete(root, path, item))
                {
                    File.Delete(path);
                    Deleted++;
                }
                else skipped.Add(item.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(item.Path);
            }
            if (timer.ElapsedMilliseconds >= 120)
            {
                progress.Report(new(Phase.DeletingOriginals, Deleted + skipped.Count, Count, item.Path, skipped.Count));
                timer.Restart();
            }
        }
        return skipped;
    }

    public void Dispose()
    {
        foreach (var stream in held) stream.Dispose();
    }
}
