#nullable disable
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace FMTextureOptimizer;

// 每张成功转换的图片记录原件属性。各 XML 独立成组，只有覆盖完整的组才允许替代游戏的目录解析。
internal sealed class TextureMappings
{
    private const string Header = "kind\tpath\tlength\tmodifiedUtc\tcount";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, Stamp> images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Config> configs = new(StringComparer.OrdinalIgnoreCase);

    internal readonly record struct Stamp(long Length, long Ticks)
    {
        internal static Stamp Read(string path)
        {
            var file = new FileInfo(path);
            return new(file.Length, file.LastWriteTimeUtc.Ticks);
        }
    }

    internal readonly record struct Map(string From, string To);
    internal sealed class Config
    {
        internal readonly Stamp Stamp;
        internal readonly List<Map> Rows;
        internal Config(Stamp stamp, List<Map> rows) => (Stamp, Rows) = (stamp, rows);
    }
    internal int ConfigCount => configs.Count;

    internal bool IsCurrent(string png) => images.TryGetValue(png, out var expected) && Stamp.Read(png) == expected;

    internal bool TryConfig(string path, out Config config) =>
        configs.TryGetValue(path, out config) && Stamp.Read(path) == config.Stamp;

    private static string FullPath(string root, string relative)
    {
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Contains('\\') ||
            relative.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Invalid relative path in mapping index.");
        return Path.GetFullPath(relative, root);
    }

    private static HashSet<string> IndexPaths(string root, string directory, CancellationToken token)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var input = new StreamReader(Path.Combine(directory, "index.tsv"), Utf8);
        if (input.ReadLine() != "path\twidth\theight\toffset\tlength")
            throw new InvalidDataException("Unexpected image index columns.");
        while (input.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            int split = line.IndexOf('\t');
            if (split < 1 || !line[..split].EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                !files.Add(FullPath(root, line[..split])))
                throw new InvalidDataException("Invalid image index path.");
        }
        return files;
    }

    internal static void Write(string root, string packDirectory, CancellationToken token)
    {
        var files = IndexPaths(root, packDirectory, token);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var writer = new StreamWriter(Path.Combine(packDirectory, "mappings.tsv"), false, Utf8);
        writer.WriteLine(Header);
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            folders.Add(Path.GetDirectoryName(path));
            var stamp = Stamp.Read(path);
            string name = Path.GetRelativePath(root, path).Replace('\\', '/');
            writer.WriteLine(FormattableString.Invariant($"png\t{name}\t{stamp.Length}\t{stamp.Ticks}\t0"));
        }

        int count = 0;
        foreach (var folder in folders)
        {
            token.ThrowIfCancellationRequested();
            string config = Path.Combine(folder, "config.xml");
            if (!File.Exists(config) || HasExtraLists(folder)) continue;
            var group = ReadXml(config, files, token);
            if (group == null) continue;
            string name = Path.GetRelativePath(root, config).Replace('\\', '/');
            writer.WriteLine(FormattableString.Invariant($"xml\t{name}\t{group.Stamp.Length}\t{group.Stamp.Ticks}\t{group.Rows.Count}"));
            foreach (var row in group.Rows)
            {
                token.ThrowIfCancellationRequested();
                writer.WriteLine($"map\t{row.From}\t{row.To}");
            }
            count++;
        }
        writer.WriteLine(FormattableString.Invariant($"end\t{files.Count}\t{count}"));
    }

    // FM 还会合并这两份旧式名单，不能用一份 config.xml 的优化包替代它们。
    internal static bool HasExtraLists(string directory) =>
        File.Exists(Path.Combine(directory, "comp_id_list.xml")) ||
        File.Exists(Path.Combine(directory, "club_id_list.xml"));

    private static bool ValidRecord(string from, string to) =>
        !string.IsNullOrWhiteSpace(from) && !string.IsNullOrWhiteSpace(to) &&
        from.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !from.Contains('\\') &&
        !from.Any(char.IsControl) && !to.Any(char.IsControl);

    private static Config ReadXml(string path, HashSet<string> files, CancellationToken token)
    {
        try
        {
            var stamp = Stamp.Read(path);
            var rows = new List<Map>();
            string directory = Path.GetDirectoryName(path);
            using var xml = XmlReader.Create(path, new XmlReaderSettings
            {
                IgnoreComments = true, IgnoreWhitespace = true, XmlResolver = null
            });
            bool maps = false;
            while (xml.Read())
            {
                token.ThrowIfCancellationRequested();
                if (xml.NodeType != XmlNodeType.Element) continue;
                if (xml.Depth == 0 && xml.Name == "record") continue;
                if (xml.Depth == 1 && xml.Name == "boolean") continue;
                if (xml.Depth == 1 && xml.Name == "list" && xml.GetAttribute("id") == "maps" && !maps)
                {
                    maps = true;
                    continue;
                }
                if (!maps || xml.Depth != 2 || xml.Name != "record") return null;
                string from = xml.GetAttribute("from"), to = xml.GetAttribute("to");
                if (!ValidRecord(from, to) || !files.Contains(Path.Combine(directory, from + ".png"))) return null;
                rows.Add(new(from, to));
            }
            return rows.Count > 0 && Stamp.Read(path) == stamp ? new(stamp, rows) : null;
        }
        catch (Exception error) when (error is XmlException or IOException or UnauthorizedAccessException)
        {
            // 无法解析的 XML 交给 FM，保留其他图包的转换结果和本目录可用的纹理优化包。
            return null;
        }
    }

    internal static void Verify(string root, string packDirectory, CancellationToken token)
    {
        var files = IndexPaths(root, packDirectory, token);
        _ = Load(root, packDirectory, files.Count, files.Contains, token);
    }

    // 校验只依赖包内索引，允许源文件变动后重转或移除已有优化包。
    internal static TextureMappings Load(string root, string directory, int imageCount,
                                       Func<string, bool> inIndex, CancellationToken token)
    {
        var result = new TextureMappings();
        string file = Path.Combine(directory, "mappings.tsv");
        if (!File.Exists(file)) file = Path.Combine(directory, "maps.tsv");
        using var input = new StreamReader(file, Utf8);
        if (input.ReadLine() != Header) throw new InvalidDataException("Unexpected mapping index columns.");
        while (input.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            var cols = line.Split('\t');
            if (cols.Length == 3 && cols[0] == "end" && result.images.Count == imageCount &&
                cols[1] == imageCount.ToString(CultureInfo.InvariantCulture) &&
                cols[2] == result.ConfigCount.ToString(CultureInfo.InvariantCulture) && input.ReadLine() == null)
                return result;
            if (cols.Length != 5 ||
                !long.TryParse(cols[2], NumberStyles.None, CultureInfo.InvariantCulture, out long length) || length <= 0 ||
                !long.TryParse(cols[3], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) || ticks > DateTime.MaxValue.Ticks ||
                !int.TryParse(cols[4], NumberStyles.None, CultureInfo.InvariantCulture, out int count))
                throw new InvalidDataException("Invalid mapping index row.");
            string path = FullPath(root, cols[1]);
            var stamp = new Stamp(length, ticks);
            if (cols[0] == "png" && count == 0 && inIndex(path) && result.images.TryAdd(path, stamp)) continue;
            if (cols[0] != "xml" || count == 0 || Path.GetFileName(path) != "config.xml")
                throw new InvalidDataException("Invalid mapping index entry.");
            var rows = new List<Map>();
            string folder = Path.GetDirectoryName(path);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var map = input.ReadLine()?.Split('\t');
                if (map == null || map.Length != 3 || map[0] != "map" || !ValidRecord(map[1], map[2]) ||
                    !result.images.ContainsKey(Path.Combine(folder, map[1] + ".png")))
                    throw new InvalidDataException("Missing image for mapping.");
                rows.Add(new(map[1], map[2]));
            }
            if (!result.configs.TryAdd(path, new(stamp, rows)))
                throw new InvalidDataException("Duplicate mapping configuration.");
        }
        throw new InvalidDataException("Incomplete mapping index.");
    }
}
