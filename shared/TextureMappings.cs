#nullable disable
using System.Globalization;
using System.IO;
using System.Xml;
using System.Text;

namespace FMTextureOptimizer;

// 索引负责定位纹理块。映射表保存图像与 FM 资源地址的关系，恢复原版前还用它核对所需的 XML。
internal sealed class TextureMappings
{
    internal const string Header = "kind\tpath\tlength\tmodifiedUtc\tcount";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, Stamp> images = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Config> configs = new(StringComparer.OrdinalIgnoreCase);
    internal IEnumerable<KeyValuePair<string, Config>> Configurations => configs;
    internal int ConfigCount => configs.Count;
    internal bool Portable { get; }

    private TextureMappings(int version) => Portable = version == 2;

    internal static bool IsImage(string path) =>
        path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jfif", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);

    internal readonly record struct Stamp(long Length, long Ticks)
    {
        internal static Stamp Read(string path)
        {
            var file = new FileInfo(path);
            return new(file.Length, file.LastWriteTimeUtc.Ticks);
        }
    }

    internal readonly record struct Map(string Source, string To);
    internal sealed class Config
    {
        internal readonly Stamp Stamp;
        internal readonly List<Map> Rows;
        internal readonly bool Complete;

        internal Config(Stamp stamp, List<Map> rows, bool complete) =>
            (Stamp, Rows, Complete) = (stamp, rows, complete);
    }

    // 导入的独立纹理没有原件时间戳。其他文件只在原件确实被换过时回退到 FM。
    internal bool IsCurrent(string path)
    {
        if (!images.TryGetValue(path, out var stamp)) return false;
        if (stamp.Length == 0) return true;
        var source = new FileInfo(path);
        return source.Exists ? source.Length == stamp.Length && source.LastWriteTimeUtc.Ticks == stamp.Ticks : Portable;
    }

    internal bool TryConfig(string path, out Config config) =>
        configs.TryGetValue(path, out config) && config.Complete && Stamp.Read(path) == config.Stamp;

    internal bool MatchesOriginal(string path, Stamp original) =>
        original.Length > 0 && images.TryGetValue(path, out var stamp) && stamp == original;

    internal static bool HasExtraLists(string directory) =>
        File.Exists(Path.Combine(directory, "comp_id_list.xml")) ||
        File.Exists(Path.Combine(directory, "club_id_list.xml"));

    private static string FullPath(string root, string relative)
    {
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Contains(':') ||
            relative.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Invalid relative path in mapping index.");
        return Path.GetFullPath(relative, root);
    }

    // 映射行以图像行的序号引用路径，避免把同一条长路径常驻多次。旧版映射只支持同目录的 PNG。
    internal static TextureMappings Load(string root, string directory, int version, int imageCount,
                                        Func<string, string> indexed, CancellationToken token)
    {
        var result = new TextureMappings(version);
        var imagesByNumber = new List<string>();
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
                !long.TryParse(cols[2], NumberStyles.None, CultureInfo.InvariantCulture, out long length) ||
                !long.TryParse(cols[3], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) || ticks > DateTime.MaxValue.Ticks ||
                !int.TryParse(cols[4], NumberStyles.None, CultureInfo.InvariantCulture, out int count))
                throw new InvalidDataException("Invalid mapping index row.");
            string path = FullPath(root, cols[1]);
            var stamp = new Stamp(length, ticks);
            if (cols[0] == (result.Portable ? "image" : "png"))
            {
                string source = indexed(path);
                if (source == null || count != 0 || (length == 0 && (!result.Portable || ticks != 0)) ||
                    !result.images.TryAdd(source, stamp))
                    throw new InvalidDataException("Invalid image stamp.");
                if (result.Portable) imagesByNumber.Add(source);
                continue;
            }
            bool complete = cols[0] == "xml";
            if ((!complete && (!result.Portable || cols[0] != "partial")) || length == 0 ||
                (!result.Portable && count == 0) || !Path.GetFileName(path).Equals("config.xml", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid mapping index entry.");
            var rows = new List<Map>();
            string folder = Path.GetDirectoryName(path);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var map = input.ReadLine()?.Split('\t');
                if (map == null || map.Length != 3 || map[0] != "map" ||
                    string.IsNullOrWhiteSpace(map[2]) || map[2].Any(char.IsControl))
                    throw new InvalidDataException("Invalid mapping.");
                string source;
                if (result.Portable)
                {
                    if (!int.TryParse(map[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pos) ||
                        (uint)pos >= (uint)imagesByNumber.Count)
                        throw new InvalidDataException("Image number out of range.");
                    source = imagesByNumber[pos];
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(map[1]) || map[1].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        throw new InvalidDataException("Invalid original file name.");
                    source = indexed(Path.Combine(folder, map[1] + ".png"));
                    if (source == null || !result.images.ContainsKey(source))
                        throw new InvalidDataException("Missing image for mapping.");
                }
                rows.Add(new(source, map[2]));
            }
            if (!result.configs.TryAdd(path, new(stamp, rows, complete)))
                throw new InvalidDataException("Duplicate mapping configuration.");
        }
        throw new InvalidDataException("Incomplete mapping index.");
    }

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    /// <summary>按 FM 扫描顺序追加旧表未收录的配置。跨盘选择时，roots 将首级逻辑目录映射到实际目录。</summary>
    internal static void ReadXml(string root, IReadOnlyList<BinImage> images, List<BinConfig> configs,
        List<BinMapping> mappings, CancellationToken token, IReadOnlyDictionary<string, string> roots = null)
    {
        var sources = new Dictionary<string, int>(images.Count, Names);
        var stems = new Dictionary<string, int>(images.Count, Names);
        var folders = new HashSet<string>(Names);
        for (int i = 0; i < images.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            string name = images[i].Path;
            sources.Add(name, i);
            string stem = Path.ChangeExtension(name, null);
            // 旧包常在同一目录留下一张同名 PNG 和备用格式，保留原有 PNG 优先级。
            if (!stems.TryAdd(stem, i) && name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                stems[stem] = i;
            string folder = name[..(name.LastIndexOf('/') + 1)];
            while (folder.Length > 0 && folders.Add(folder))
                folder = folder[..(folder.LastIndexOf('/', folder.Length - 2) + 1)];
        }
        if (roots == null) folders.Add("");
        foreach (var config in configs) folders.Remove(config.Path[..(config.Path.LastIndexOf('/') + 1)]);
        // 同级目录按名称遍历，子目录的配置先于其父级登记。
        foreach (string folder in folders.OrderBy(f => f, Comparer<string>.Create(CompareFolders)))
        {
            token.ThrowIfCancellationRequested();
            int split = folder.IndexOf('/');
            string physical = roots == null ? Path.Combine(root, folder)
                : Path.Combine(roots[folder[..split]], folder[(split + 1)..]);
            string file = Path.Combine(physical, "config.xml");
            if (!File.Exists(file)) continue;
            var stamp = Stamp.Read(file);
            if (stamp.Length == 0) continue;
            string directory = Path.GetFileName(Path.TrimEndingDirectorySeparator(physical));
            var rows = new List<BinMapping>();
            bool complete = !HasExtraLists(physical), maps = false;
            bool? hasUnpacked = null;
            try
            {
                using var xml = XmlReader.Create(file, new XmlReaderSettings
                {
                    IgnoreComments = true, IgnoreWhitespace = true, XmlResolver = null
                });
                while (xml.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (xml.NodeType == XmlNodeType.EndElement && xml.Depth == 1) maps = false;
                    if (xml.NodeType != XmlNodeType.Element) continue;
                    if (xml.Depth == 0 && xml.Name == "record") continue;
                    if (xml.Depth == 1 && xml.Name == "boolean") continue;
                    if (xml.Depth == 1 && xml.Name == "list" && xml.GetAttribute("id") == "maps")
                    {
                        maps = !xml.IsEmptyElement;
                        continue;
                    }
                    string from = xml.GetAttribute("from"), to = xml.GetAttribute("to");
                    if (!maps || xml.Depth != 2 || xml.Name != "record" ||
                        string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to) ||
                        from.Any(char.IsControl) || to.Any(char.IsControl))
                    {
                        complete = false;
                        continue;
                    }
                    int image = Resolve(folder, directory, from, sources, stems);
                    if (image < 0)
                    {
                        // 未安装的替代款不影响已安装图片。仍有未转换图片时，保留 FM 补查原件的机会。
                        if (from.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                            (hasUnpacked ??= Directory.EnumerateFiles(physical)
                                .Any(p => IsImage(p) && !sources.ContainsKey(folder + Path.GetFileName(p)))))
                            complete = false;
                        continue;
                    }
                    if (images[image].Path.LastIndexOf('/') + 1 != folder.Length) complete = false;
                    rows.Add(new BinMapping(image, configs.Count, to, ResourceKeys.Parse(to)));
                }
            }
            catch (XmlException)
            {
                // 语法损坏时不提交半组映射，交给游戏的原有扫描处理。
                rows.Clear();
                complete = false;
            }
            if (Stamp.Read(file) != stamp) throw new IOException($"Configuration changed during conversion: {file}");
            configs.Add(new BinConfig(folder + "config.xml", stamp.Length, stamp.Ticks, complete));
            mappings.AddRange(rows.OrderBy(m => images[m.Image].Path, Names));
        }
    }

    private static int CompareFolders(string a, string b)
    {
        string[] left = a.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] right = b.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            int delta = Names.Compare(left[i], right[i]);
            if (delta != 0) return delta;
        }
        return right.Length.CompareTo(left.Length);
    }

    private static int Resolve(string folder, string directory, string from,
        Dictionary<string, int> sources, Dictionary<string, int> stems)
    {
        if (Path.IsPathRooted(from) || from.Contains(':')) return -1;
        string relative = from.Replace('\\', '/');
        if (relative.Contains('/'))
        {
            string[] segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Contains("..")) return -1;
            relative = string.Join("/", segments.Where(s => s != "."));
        }
        // 有的球衣名在扩展名前含空格。以原始相对名直接查表，避免 Windows 规范化路径时丢失空格。
        int Find(string path) =>
            sources.TryGetValue(path, out int index) || stems.TryGetValue(path, out index) ? index : -1;
        int result = Find(folder + relative);
        if (result >= 0) return result;
        // 一些球场包把 config.xml 本身也放进了 images，from 仍保留 images/ 前缀。
        int slash = relative.IndexOf('/');
        if (slash < 0 || !Names.Equals(relative[..slash], directory)) return -1;
        return Find(folder + relative[(slash + 1)..]);
    }
}
