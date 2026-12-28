using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace FMTextureOptimizer;

internal readonly record struct ImageEntry(string Source, int Width, int Height, long Offset, int Length);
internal readonly record struct Timings(long Read, long Decode, long Upload);

// 每个包只开放一个只读句柄；复用的压缩缓冲区和 Unity 纹理仅在游戏主线程使用。
internal class TextureArchive : IDisposable
{
    internal const string FolderName = "FMTextureOptimizer";
    internal const string LegacyFolderName = "FacePackLab.cache";

    internal static bool IsCurrentFolder(string path) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).Equals(FolderName, StringComparison.OrdinalIgnoreCase);

    internal static string DataPath(string directory) =>
        Path.Combine(directory, IsCurrentFolder(directory) ? "textures.bin" : "data.bin");

    // 同级优先使用新版目录。保留旧包作为用户数据，不用它补齐损坏的新包。
    internal static string SelectFolder(string root)
    {
        string current = Path.Combine(root, FolderName);
        if (Directory.Exists(current) || File.Exists(current)) return current;
        return Path.Combine(root, LegacyFolderName);
    }

    private readonly SafeFileHandle data;
    private readonly Dictionary<string, ImageEntry> images = new(StringComparer.OrdinalIgnoreCase);
    private readonly byte[] buffer;
    internal string Kind { get; }
    internal bool IsBc3 => Kind is "bc3" or "bc3mips" or "bc3zstd";
    internal bool StoredMipmaps => Kind is "bc3mips" or "bc3zstd";
    internal IEnumerable<ImageEntry> Entries => images.Values;
    internal int Count => images.Count;

    internal static long BlockBytes(int width, int height, bool mipmaps)
    {
        long bytes = 0;
        // 每级按 4×4 块向上取整，最小的 2×2 和 1×1 各占一个完整的 16 字节块。
        while (true)
        {
            bytes += 16L * ((width + 3) / 4) * ((height + 3) / 4);
            if (!mipmaps || (width == 1 && height == 1)) return bytes;
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
        }
    }

    internal TextureArchive(string directory, string graphics, string kind = "bc3zstd", bool allowJpg = false)
    {
        Kind = kind;
        string prefix = Path.GetFullPath(graphics);
        if (!Path.EndsInDirectorySeparator(prefix)) prefix += Path.DirectorySeparatorChar;
        using var lines = File.OpenText(Path.Combine(directory, "index.tsv"));
        if (lines.ReadLine() != "path\twidth\theight\toffset\tlength")
            throw new InvalidDataException("Unexpected image index columns.");
        var file = DataPath(directory);
        long fileSize = new FileInfo(file).Length;
        int maxLength = 0;
        while (lines.ReadLine() is string line)
        {
            var cols = line.Split('\t');
            if (cols.Length != 5 || Path.IsPathRooted(cols[0]))
                throw new InvalidDataException("Invalid image index row.");
            string path = Path.GetFullPath(cols[0], prefix);
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !(path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                  (allowJpg && path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("Invalid graphics path: " + cols[0]);
            int width = int.Parse(cols[1], CultureInfo.InvariantCulture);
            int height = int.Parse(cols[2], CultureInfo.InvariantCulture);
            long offset = long.Parse(cols[3], CultureInfo.InvariantCulture);
            int length = int.Parse(cols[4], CultureInfo.InvariantCulture);
            if (width <= 0 || height <= 0 || (long)width * height > int.MaxValue / 4 ||
                offset < 0 || length <= 0 || offset > fileSize - length ||
                (IsBc3 && ((width | height) % 4 != 0 ||
                           (kind != "bc3zstd" && length != BlockBytes(width, height, StoredMipmaps)))))
                throw new InvalidDataException("Invalid image extent: " + cols[0]);
            images.Add(path, new(path, width, height, offset, length));
            maxLength = Math.Max(maxLength, length);
        }
        if (images.Count == 0) throw new InvalidDataException("No entries in " + kind);
        buffer = new byte[maxLength];
        data = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
    }

    internal bool Find(string path, out ImageEntry entry) =>
        images.TryGetValue(path, out entry) || (path.Contains('/') && images.TryGetValue(path.Replace('/', '\\'), out entry));

    internal byte[] ReadBlock(ImageEntry entry)
    {
        int pos = 0;
        while (pos < entry.Length)
        {
            int count = RandomAccess.Read(data, buffer.AsSpan(pos, entry.Length - pos), entry.Offset + pos);
            if (count == 0) throw new EndOfStreamException("Incomplete texture block.");
            pos += count;
        }
        return buffer;
    }

    public void Dispose() => data.Dispose();
}
