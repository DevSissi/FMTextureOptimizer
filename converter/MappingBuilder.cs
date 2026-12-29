using System.IO;
using System.Text;
using System.Xml;
using static FMTextureOptimizer.TextureMappings;

namespace FMTextureOptimizer.Converter;

// 将 XML 中的无扩展名引用解析到实际索引行，不同目录下的同名图各自保留。
internal static class MappingBuilder
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static void Write(string root, string staging, CancellationToken token, List<Input> inputs,
        IReadOnlyDictionary<string, Config>? retained = null, ISet<string>? archived = null)
    {
        var sources = new Dictionary<string, int>(Names);
        var scanned = inputs.ToDictionary(item => item.Path, Names);
        var stems = new Dictionary<string, string>(Names);
        var folders = new HashSet<string>(Names);
        using var writer = new StreamWriter(Path.Combine(staging, "mappings.tsv"), false, new UTF8Encoding(false));
        writer.WriteLine(Header);
        using var index = File.OpenText(Path.Combine(staging, "index.tsv"));
        _ = index.ReadLine();
        while (index.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            string name = line[..line.IndexOf('\t')];
            string path = Path.GetFullPath(name, root);
            sources.Add(path, sources.Count);
            Stamp stamp = default;
            if (archived == null || !archived.Contains(path))
            {
                // 批量编码可能持续很久，结束时重新取时间戳会把中途换入的新文件误认为待删原件。
                var original = scanned[name];
                stamp = new(original.Size, original.ModifiedUtc);
                string? folder = Path.GetDirectoryName(path);
                while (folder != null && folders.Add(folder) && !Names.Equals(root, folder))
                    folder = Path.GetDirectoryName(folder);
            }
            string stem = Path.ChangeExtension(path, null);
            // 旧包常在同一目录留下一张同名 PNG 和备用格式，FM 原有 PNG 的优先级不变。
            if (!stems.TryAdd(stem, path) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                stems[stem] = path;
            writer.WriteLine(FormattableString.Invariant($"image\t{name}\t{stamp.Length}\t{stamp.Ticks}\t0"));
        }

        var configs = new Dictionary<string, Config>(Names);
        if (retained != null)
            foreach (var existing in retained) configs.Add(existing.Key, existing.Value);
        foreach (var folder in folders)
        {
            token.ThrowIfCancellationRequested();
            string file = Path.Combine(folder, "config.xml");
            if (configs.ContainsKey(file) || !File.Exists(file)) continue;
            var group = ReadConfig(file, sources, stems, token);
            if (group != null) configs.Add(file, group);
        }

        // FM 按同级目录名称递归，最后解析父级配置。路径冲突时此顺序决定游戏选中哪一张。
        foreach (var (file, config) in configs.OrderBy(p => p.Key, Comparer<string>.Create(CompareConfig)))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetRelativePath(root, file).Replace('\\', '/');
            string kind = config.Complete ? "xml" : "partial";
            writer.WriteLine(FormattableString.Invariant(
                $"{kind}\t{name}\t{config.Stamp.Length}\t{config.Stamp.Ticks}\t{config.Rows.Count}"));
            foreach (var map in config.Rows.OrderBy(m => m.Source, Names))
                writer.WriteLine(FormattableString.Invariant($"map\t{sources[map.Source]}\t{map.To}"));
        }
        writer.WriteLine(FormattableString.Invariant($"end\t{sources.Count}\t{configs.Count}"));
    }

    private static int CompareConfig(string? a, string? b)
    {
        var left = Path.GetDirectoryName(a!)!.Split(Path.DirectorySeparatorChar);
        var right = Path.GetDirectoryName(b!)!.Split(Path.DirectorySeparatorChar);
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            int delta = Names.Compare(left[i], right[i]);
            if (delta != 0) return delta;
        }
        return right.Length.CompareTo(left.Length);
    }

    private static Config? ReadConfig(string path, Dictionary<string, int> sources,
                                      Dictionary<string, string> stems, CancellationToken token)
    {
        string folder = Path.GetDirectoryName(path)!;
        var stamp = Stamp.Read(path);
        if (stamp.Length == 0) return null;
        var rows = new List<Map>();
        bool complete = !HasExtraLists(folder), maps = false;
        bool? hasUnpacked = null;
        try
        {
            using var xml = XmlReader.Create(path, new XmlReaderSettings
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
                string? from = xml.GetAttribute("from"), to = xml.GetAttribute("to");
                if (!maps || xml.Depth != 2 || xml.Name != "record" ||
                    string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to) ||
                    from.Any(char.IsControl) || to.Any(char.IsControl))
                {
                    complete = false;
                    continue;
                }
                string? image = Resolve(folder, from, sources, stems);
                if (image == null)
                {
                    // 有些整合包的配置还列着没有安装的画面。仅当本目录确实有未转换的图，
                    // 或引用跨越目录时，才需要由 FM 补查这一组。
                    if (from.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                        (hasUnpacked ??= Directory.EnumerateFiles(folder).Any(p => IsImage(p) && !sources.ContainsKey(p))))
                        complete = false;
                    continue;
                }
                if (!Names.Equals(folder, Path.GetDirectoryName(image))) complete = false;
                rows.Add(new(image, to));
            }
        }
        catch (XmlException)
        {
            // 无法确定的配置继续走游戏原有扫描，不提交半组映射。
            return new(stamp, [], false);
        }
        if (Stamp.Read(path) != stamp) throw new IOException($"Configuration changed during conversion: {path}");
        return new(stamp, rows, complete);
    }

    private static string? Resolve(string folder, string from, Dictionary<string, int> sources,
                                   Dictionary<string, string> stems)
    {
        if (Path.IsPathRooted(from) || from.Contains(':')) return null;
        string relative = from.Replace('\\', '/');
        if (relative.Split('/').Contains("..")) return null;
        // 有的球衣名在扩展名前含空格。直接规范化无扩展名的路径会被 Windows 去掉尾部空格。
        string source = Path.ChangeExtension(Path.GetFullPath(relative + ".png", folder), null);
        if (sources.ContainsKey(source)) return source;
        if (stems.TryGetValue(source, out var image)) return image;
        // 一些球场包把 config.xml 本身也放进了 images，from 仍保留 images/ 前缀。
        int slash = relative.IndexOf('/');
        if (slash < 0 || !Names.Equals(relative[..slash], Path.GetFileName(folder))) return null;
        source = Path.ChangeExtension(Path.GetFullPath(relative[(slash + 1)..] + ".png", folder), null);
        return sources.ContainsKey(source) ? source : stems.GetValueOrDefault(source);
    }
}
