#nullable disable
using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace FMTextureOptimizer;

/// <summary>按原序读取 1.x 图包的元数据，压缩帧按需读取。旧包没有帧校验和，迁移时须解压核验。</summary>
internal sealed class LegacyBin : IBinSource
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly SafeFileHandle file;
    private readonly List<BinFrame> frames = new();
    private readonly List<BinImage> images = new();
    private readonly List<BinConfig> configs = new();
    private readonly List<BinMapping> mappings = new();

    public string FilePath { get; }
    public IReadOnlyList<BinFrame> Frames => frames;
    public IReadOnlyList<BinImage> Images => images;
    public IReadOnlyList<BinConfig> Configs => configs;
    public IReadOnlyList<BinMapping> Mappings => mappings;
    internal IReadOnlyList<string> Files { get; }
    // 0 为只有图像索引的旧库，1 为同目录 PNG 映射，2 为可脱离 XML 的便携映射。
    internal int Version { get; }

    /// <summary>从包含 index.tsv 的目录打开旧包。停用后目录层级有变化时，root 指向存放原 XML 的根目录。</summary>
    internal static LegacyBin Open(string directory, CancellationToken token = default, string root = null) =>
        new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), token, root);

    private LegacyBin(string directory, CancellationToken token, string root)
    {
        token.ThrowIfCancellationRequested();
        string current = Path.Combine(directory, "textures.bin");
        string legacy = Path.Combine(directory, "data.bin");
        string manifest = Path.Combine(directory, "manifest.json");
        string approved = Path.Combine(directory, "approved.tsv");
        string index = Path.Combine(directory, "index.tsv");
        using var metadata = File.Exists(manifest) ? JsonDocument.Parse(File.ReadAllBytes(manifest)) : null;
        bool oldName = metadata == null
            ? File.Exists(legacy)
            : metadata.RootElement.GetProperty("format").GetString() == "FacePackLab";
        FilePath = oldName ? legacy : current;
        string table = Path.Combine(directory, oldName ? "maps.tsv" : "mappings.tsv");
        var files = new List<string> { FilePath, index };
        var paths = new Dictionary<string, int>(Names);
        file = File.OpenHandle(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
        try
        {
            ReadIndex(index, paths, token);
            if (metadata != null)
            {
                Version = ReadManifest(metadata.RootElement);
                files.Add(manifest);
            }
            else if (oldName && File.Exists(table)) Version = 1;
            else if (!oldName && (!File.Exists(approved) || File.Exists(table)))
                throw new InvalidDataException("Missing texture pack manifest.");
            if (Version != 0)
            {
                ReadMappings(table, paths, token);
                files.Add(table);
            }
            if (Version < 2)
            {
                // 双文件包和早期 PNG 包只缓存部分或全部纹理，缺少的映射仍以原件为准。
                TextureMappings.ReadXml(root ?? Directory.GetParent(directory).FullName, images, configs, mappings, token);
                if (Version == 0 && File.Exists(approved))
                {
                    ReadApproved(approved, paths, token);
                    files.Add(approved);
                }
            }
            Files = files;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private void ReadIndex(string path, Dictionary<string, int> paths, CancellationToken token)
    {
        using var input = new StreamReader(path, BinFormat.Utf8);
        if (input.ReadLine() != "path\twidth\theight\toffset\tlength")
            throw new InvalidDataException("Unexpected image index columns.");
        long size = RandomAccess.GetLength(file), cursor = 0;
        while (input.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            var fields = line.Split('\t');
            if (fields.Length != 5 || !paths.TryAdd(fields[0], images.Count) ||
                !TryNumber(fields[1], out int width) || !TryNumber(fields[2], out int height) ||
                !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out long offset) ||
                !TryNumber(fields[4], out int length) || offset != cursor || length > size - offset)
                throw new InvalidDataException($"Invalid texture entry at line {images.Count + 2}.");
            var frame = new BinFrame(offset, length, width, height, 0);
            BinFormat.Validate(frame);
            frames.Add(frame);
            var image = new BinImage(fields[0], frames.Count - 1, 0, 0);
            BinFormat.Validate(image, frames.Count);
            images.Add(image);
            cursor += length;
        }
        if (images.Count == 0 || cursor != size) throw new InvalidDataException("Empty pack or unindexed texture data.");
    }

    private static bool TryNumber(string value, out int number) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private int ReadManifest(JsonElement data)
    {
        int version = data.GetProperty("version").GetInt32();
        if (data.GetProperty("format").GetString() is not ("FMTextureOptimizer" or "FacePackLab") ||
            version is not (1 or 2) || data.GetProperty("codec").GetString() != "bc3zstd" ||
            !data.GetProperty("complete").GetBoolean() || data.GetProperty("imageCount").GetInt32() != images.Count)
            throw new InvalidDataException("Unknown or incomplete pack manifest.");
        var selected = data.GetProperty("selection").EnumerateArray().Select(x => x.GetString()).ToHashSet(Names);
        foreach (var image in images)
        {
            int slash = image.Path.IndexOf('/');
            if (!selected.Contains(slash == -1 ? "." : image.Path[..slash]))
                throw new InvalidDataException("Unexpected source outside the selected folders.");
        }
        return version;
    }

    private void ReadMappings(string path, Dictionary<string, int> paths, CancellationToken token)
    {
        bool portable = Version == 2;
        var configPaths = new HashSet<string>(Names);
        var stamped = new bool[images.Count];
        // 便携表中的序号指向映射文件内的 image 行，不保证与 index.tsv 的行号相同。
        var byNumber = new List<int>(images.Count);
        using var input = new StreamReader(path, BinFormat.Utf8);
        if (input.ReadLine() != "kind\tpath\tlength\tmodifiedUtc\tcount")
            throw new InvalidDataException("Unexpected mapping index columns.");
        while (input.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            var cols = line.Split('\t');
            if (cols.Length == 3 && cols[0] == "end" && byNumber.Count == images.Count &&
                cols[1] == images.Count.ToString(CultureInfo.InvariantCulture) &&
                cols[2] == configs.Count.ToString(CultureInfo.InvariantCulture) && input.ReadLine() == null) return;
            if (cols.Length != 5 ||
                !long.TryParse(cols[2], NumberStyles.None, CultureInfo.InvariantCulture, out long length) ||
                !long.TryParse(cols[3], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
                !TryNumber(cols[4], out int count))
                throw new InvalidDataException("Invalid mapping index row.");
            if (cols[0] == (portable ? "image" : "png"))
            {
                if (!paths.TryGetValue(cols[1], out int index) || stamped[index] || count != 0 ||
                    ticks > DateTime.MaxValue.Ticks || (length == 0 && (!portable || ticks != 0)))
                    throw new InvalidDataException("Invalid image stamp.");
                stamped[index] = true;
                byNumber.Add(index);
                images[index] = images[index] with { SourceSize = length, ModifiedUtc = ticks };
                continue;
            }
            bool complete = cols[0] == "xml";
            if ((!complete && (!portable || cols[0] != "partial")) || length == 0 || (!portable && count == 0) ||
                !Names.Equals(Path.GetFileName(cols[1]), "config.xml") || !configPaths.Add(cols[1]))
                throw new InvalidDataException("Invalid mapping configuration.");
            var config = new BinConfig(cols[1], length, ticks, complete);
            BinFormat.Validate(config);
            configs.Add(config);
            string folder = config.Path[..(config.Path.LastIndexOf('/') + 1)];
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var map = input.ReadLine()?.Split('\t');
                if (map == null || map.Length != 3 || map[0] != "map")
                    throw new InvalidDataException("Invalid mapping.");
                int image;
                if (portable)
                {
                    if (!TryNumber(map[1], out int pos) || (uint)pos >= (uint)byNumber.Count)
                        throw new InvalidDataException("Image number out of range.");
                    image = byNumber[pos];
                }
                else if (string.IsNullOrWhiteSpace(map[1]) || map[1].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                         !paths.TryGetValue(folder + map[1] + ".png", out image) || !stamped[image])
                    throw new InvalidDataException("Missing image for mapping.");
                var row = new BinMapping(image, configs.Count - 1, map[2], ResourceKeys.Parse(map[2]));
                BinFormat.Validate(row, images.Count, configs.Count);
                mappings.Add(row);
            }
        }
        throw new InvalidDataException("Incomplete mapping index.");
    }

    private void ReadApproved(string path, Dictionary<string, int> paths, CancellationToken token)
    {
        using var input = new StreamReader(path, BinFormat.Utf8);
        if (input.ReadLine() != "path\tuid") throw new InvalidDataException("Unexpected supplemental map header.");
        var existing = mappings.Select(x => x.Resource).ToHashSet();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var folders = new Dictionary<string, int>(Names);
        for (int i = 0; i < configs.Count; i++) folders.Add(configs[i].Path, i);
        while (input.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            var fields = line.Split('\t');
            if (fields.Length != 2 || !paths.TryGetValue(fields[0], out int image) ||
                fields[1].Length == 0 || fields[1].Any(c => c < '0' || c > '9') ||
                fields[1] != Path.GetFileNameWithoutExtension(fields[0]) || !ids.Add(fields[1]))
                throw new InvalidDataException("Invalid approved portrait.");
            // 已核准行只为 XML 没有登记的人物补图，不根据其他文件名推断身份。
            var resource = ResourceKeys.Portrait(fields[1]);
            if (existing.Contains(resource)) continue;
            string xml = fields[0][..(fields[0].LastIndexOf('/') + 1)] + "config.xml";
            if (!folders.TryGetValue(xml, out int config))
            {
                folders.Add(xml, config = configs.Count);
                configs.Add(new BinConfig(xml, 0, 0, false));
            }
            mappings.Add(new BinMapping(image, config, "graphics/pictures/person/" + fields[1] + "/portrait", resource));
        }
    }

    public void ReadFrame(int index, Span<byte> destination)
    {
        var frame = frames[index];
        BinFile.ReadExactly(file, destination[..frame.Length], frame.Offset);
    }

    public void Dispose() => file.Dispose();
}
