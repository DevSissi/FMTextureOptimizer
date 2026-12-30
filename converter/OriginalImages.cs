using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace FMTextureOptimizer.Converter;

// 仅由独立的删除按钮创建。核对、确认和删除期间保持图包只读，绝不从包内路径直接生成删除目标。
internal sealed class OriginalImages : IDisposable
{
    private sealed record Candidate(Input Item, string Root, string Path, byte[] Digest);
    private readonly List<SafeFileHandle> held = [];
    private readonly List<Candidate> candidates = [];
    private string? preparedRoot;
    internal int Count => candidates.Count;
    internal long Bytes => candidates.Sum(item => item.Item.Size);
    internal int Deleted { get; private set; }
    internal string[] Groups => candidates.GroupBy(item => Path.GetDirectoryName(item.Path), StringComparer.OrdinalIgnoreCase)
        .Select(group => $"{group.Key}   {group.Count():N0} 张   {group.Sum(file => file.Item.Size):N0} 字节").ToArray();

    /// <summary>仅核对界面勾选的扫描结果。生成待确认的明细，此阶段不改动原件。</summary>
    internal void Prepare(Selection input, CancellationToken token, IProgress<JobProgress> progress,
        string? outputDirectory = null)
    {
        token.ThrowIfCancellationRequested();
        PackManagement.RequireSingleLayout(input.Root, outputDirectory);
        string[] children = input.Children.Select(path => path.Replace('\\', '/') + "/").ToArray();
        var selected = input.Files.Where(item => !item.Linked && item.Size > 0 && TextureMappings.IsImage(item.Path) &&
            !children.Any(prefix => item.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        var packs = outputDirectory == null ? PackManagement.Installed(input.Root, token) :
            PackManagement.List(outputDirectory, token);
        foreach (var pack in packs.Reverse().Where(p => p.Enabled && p.Valid))
        {
            if (selected.Count == 0) break;
            foreach (string file in pack.Files) held.Add(File.OpenHandle(file));
            using var source = pack.Open(token);
            if (source is LegacyBin { Version: < 2 }) continue;
            // 同一路径可能有多版图片。只让当前优先级最高的记录证明原图已入包。
            var matches = new List<(Input Item, int Row)>();
            for (int i = source.Images.Count - 1; i >= 0; i--)
            {
                token.ThrowIfCancellationRequested();
                var image = source.Images[i];
                if (selected.Remove(image.Path, out var item) && item.Size == image.SourceSize &&
                    item.ModifiedUtc == image.ModifiedUtc) matches.Add((item, i));
            }
            if (matches.Count == 0) continue;
            PackManagement.Verify(source, token, progress, Phase.CheckingOriginals);
            CheckFiles(input, source, matches, token, progress);
        }
        token.ThrowIfCancellationRequested();
        preparedRoot = input.Root;
    }

    private void CheckFiles(Selection input, IBinSource source, List<(Input Item, int Row)> matches,
        CancellationToken token, IProgress<JobProgress> progress)
    {
        LegacyCheck? legacy = null;
        var timer = Stopwatch.StartNew();
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var (item, row) = matches[i];
            var image = source.Images[row];
            if (i == matches.Count - 1 || timer.ElapsedMilliseconds >= 120)
            {
                progress.Report(new(Phase.CheckingOriginals, matches.Count - 1 - i, matches.Count, item.Path));
                timer.Restart();
            }
            string root = input.Roots == null ? input.Root :
                TextureMappings.ResolveRoot(input.Roots, item.Path)?.Root ?? throw new MissingOriginalException(item.Path);
            string path = Path.GetFullPath(item.Source(input.Root));
            try
            {
                if (!CanDelete(root, path, item)) continue;
                byte[]? digest = image.SourceHash;
                if (digest == null)
                {
                    legacy ??= new LegacyCheck();
                    digest = legacy.Match(source, image.Frame, path, token);
                    if (digest == null) continue;
                }
                else
                {
                    using var file = File.OpenRead(path);
                    if (!SHA256.HashData(file).AsSpan().SequenceEqual(digest)) continue;
                }
                candidates.Add(new(item, root, path, digest));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 弹窗只列出能核对的原件。扫描后已被移走或独占的文件保留。
                continue;
            }
        }
    }

    // 旧包缺原件摘要，大小和时间不足以证明图片未改。只在手动删除前比较完整 BC3 内容。
    private sealed class LegacyCheck
    {
        private readonly PortraitEncoder encoder = new();
        private byte[] compressed = [], archived = [], current = [];

        internal byte[]? Match(IBinSource source, int index, string path, CancellationToken token)
        {
            var frame = source.Frames[index];
            if (frame.Codec != FrameCodec.Bc3Zstd) return null;
            byte[] bytes = File.ReadAllBytes(path);
            byte[] digest = SHA256.HashData(bytes);
            EncodedImage encoded;
            try { encoded = encoder.Encode(bytes, token, out _, forceBc3: true); }
            catch (BadImageException) { return null; }
            if (frame.Width != encoded.Width || frame.Height != encoded.Height) return null;
            if (compressed.Length < frame.Length) compressed = GC.AllocateUninitializedArray<byte>(frame.Length);
            var payload = compressed.AsSpan(0, frame.Length);
            source.ReadFrame(index, payload);
            if (payload.SequenceEqual(encoded.Payload)) return digest;

            // 不同的 Zstd 版本和压缩级别可以对应完全相同的纹理。
            BinFormat.VerifyFrame(frame, payload, ref archived);
            BinFormat.VerifyFrame(frame with { Length = encoded.Payload.Length }, encoded.Payload, ref current);
            int count = frame.DecodedBytes;
            return archived.AsSpan(0, count).SequenceEqual(current.AsSpan(0, count)) ? digest : null;
        }
    }

    private static bool CanDelete(string root, string path, Input item)
    {
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0 ||
            file.Length != item.Size || file.LastWriteTimeUtc.Ticks != item.ModifiedUtc) return false;
        for (var folder = file.Directory; folder != null; folder = folder.Parent)
        {
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            if (string.Equals(folder.FullName, root, StringComparison.OrdinalIgnoreCase)) return true;
            if (Directory.Exists(PackLayout.Current.At(folder.FullName)) ||
                Directory.Exists(PackLayout.Legacy.At(folder.FullName))) return false;
        }
        return false;
    }

    /// <summary>仅在用户确认明细后调用。返回已改变或无法删除的原图，停止后保留尚未处理的所有文件。</summary>
    internal List<string> DeleteConfirmed(string root, CancellationToken token, IProgress<JobProgress> progress)
    {
        if (!string.Equals(root, preparedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("No matching original image selection was verified.");
        preparedRoot = null;
        var skipped = new List<string>();
        var timer = Stopwatch.StartNew();
        foreach (var candidate in candidates)
        {
            if (token.IsCancellationRequested) break;
            try
            {
                if (DeleteUnchanged(candidate, token)) Deleted++;
                else skipped.Add(candidate.Item.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(candidate.Item.Path);
            }
            if (timer.ElapsedMilliseconds >= 120)
            {
                progress.Report(new(Phase.DeletingOriginals, Deleted + skipped.Count, Count, candidate.Item.Path, skipped.Count));
                timer.Restart();
            }
        }
        return skipped;
    }

    // 通过同一个句柄读取和标记删除。确认期间可能改动文件，在重验和删除之间也不能让其他进程替换目标。
    private static bool DeleteUnchanged(Candidate candidate, CancellationToken token)
    {
        const uint readAndDelete = 0x80000000 | 0x00010000;
        const uint openReparsePoint = 0x00200000;
        const int fileDispositionInfo = 4;
        using var handle = CreateFileW(candidate.Path, readAndDelete, FileShare.Read, IntPtr.Zero, FileMode.Open,
            openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !CanDelete(candidate.Root, candidate.Path, candidate.Item)) return false;
        using var file = new FileStream(handle, FileAccess.Read);
        if (!SHA256.HashData(file).AsSpan().SequenceEqual(candidate.Digest) || token.IsCancellationRequested) return false;
        int delete = 1;
        return SetFileInformationByHandle(handle, fileDispositionInfo, ref delete, sizeof(int));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        FileMode creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref int info, int size);

    public void Dispose()
    {
        preparedRoot = null;
        foreach (var handle in held) handle.Dispose();
    }
}
