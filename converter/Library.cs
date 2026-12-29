using System.Globalization;
using System.IO;
using System.Text;

namespace FMTextureOptimizer.Converter;

// 只有纹理包时直接预览已转换的图。不持有常驻文件句柄，也不提供从 BC3 还原原件的操作。
internal sealed class Library
{
    internal record Entry(string Path, int Width, int Height, long Offset, int Length);
    private readonly string file;
    internal List<Entry> Entries { get; } = [];
    internal long Size { get; }
    internal int Additional { get; }

    private Library(string directory, PackLayout layout, CancellationToken token, Manifest? manifest)
    {
        var folder = new DirectoryInfo(directory);
        var items = folder.GetFileSystemInfos();
        var expected = new HashSet<string>([layout.Data, "index.tsv"], StringComparer.Ordinal);
        if (manifest == null) expected.Add("approved.tsv");
        else expected.UnionWith([layout.Mappings, "manifest.json"]);
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0 || items.Length != expected.Count ||
            items.Any(item => item is not FileInfo || (item.Attributes & FileAttributes.ReparsePoint) != 0 ||
                              !expected.Remove(item.Name)))
            throw new ForeignPackException(directory);
        file = Path.Combine(directory, layout.Data);
        Size = items.Cast<FileInfo>().Sum(f => f.Length);
        long total = new FileInfo(file).Length, cursor = 0;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var index = File.OpenText(Path.Combine(directory, "index.tsv"));
        if (index.ReadLine() != "path\twidth\theight\toffset\tlength")
            throw new InvalidDataException("Unexpected library header.");
        while (index.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            var fields = line.Split('\t');
            if (fields.Length != 5 || (manifest == null && (!fields[0].StartsWith("faces/", StringComparison.OrdinalIgnoreCase) ||
                !fields[0].EndsWith(".png", StringComparison.OrdinalIgnoreCase))) ||
                !TextureMappings.IsImage(fields[0]) || !paths.Add(fields[0]) || fields[0].Contains(':') ||
                fields[0].Contains('\\') || fields[0].Split('/').Any(part => part is "" or "." or "..") ||
                !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int w) ||
                !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int h) ||
                !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out long off) ||
                !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out int len) ||
                off != cursor || len <= 0 || len > total - off)
                throw new InvalidDataException("Invalid library index.");
            _ = PortraitEncoder.ChainLength(w, h);
            Entries.Add(new(fields[0], w, h, off, len));
            cursor += len;
        }
        if (Entries.Count == 0 || cursor != total) throw new InvalidDataException("Library size mismatch.");
        if (manifest != null)
        {
            if (Entries.Count != manifest.ImageCount) throw new InvalidDataException("Manifest count mismatch.");
            return;
        }
        using var supplemental = File.OpenText(Path.Combine(directory, "approved.tsv"));
        if (supplemental.ReadLine() != "path\tuid")
            throw new InvalidDataException("Unexpected library map header.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (supplemental.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            int split = line.IndexOf('\t');
            if (split < 1) throw new InvalidDataException("Invalid library map.");
            string image = line[..split], uid = line[(split + 1)..];
            if (!paths.Contains(image) || uid.Length == 0 || !uid.All(char.IsAsciiDigit) ||
                uid != Path.GetFileNameWithoutExtension(image) || !ids.Add(uid))
                throw new InvalidDataException("Invalid library reference.");
        }
        Additional = ids.Count;
    }

    internal static Library? Open(string root, PackLayout layout, CancellationToken token, Manifest? manifest)
    {
        try { return new Library(layout.At(root), layout, token, manifest); }
        catch (Exception error) when (error is ForeignPackException or IOException or
                                       InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }

    internal PhotoPair Read(int index)
    {
        Entry item = Entries[index];
        using var stream = File.OpenRead(file);
        stream.Position = item.Offset;
        byte[] data = new byte[item.Length];
        stream.ReadExactly(data);
        return PhotoPair.FromLibrary(item.Path, new(item.Width, item.Height, data, false), index);
    }
}
