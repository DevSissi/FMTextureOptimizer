#nullable disable
using System.IO;
using System.Xml;

namespace FMTextureOptimizer;

// 原图转换和双文件旧包共用相同的 XML 解析规则。图像序号只引用成功入包的路径。
internal static class TextureMappings
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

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

    internal static bool HasExtraLists(string directory) =>
        File.Exists(Path.Combine(directory, "comp_id_list.xml")) ||
        File.Exists(Path.Combine(directory, "club_id_list.xml"));

    /// <summary>按完整路径段匹配最长的选中根。目录传入末尾带斜杠的相对路径，未选中的上级没有对应来源。</summary>
    internal static (string Root, string Relative)? ResolveRoot(IReadOnlyDictionary<string, string> roots, string path)
    {
        for (int split = path.LastIndexOf('/'); split > 0; split = path.LastIndexOf('/', split - 1))
            if (roots.TryGetValue(path[..split], out string directory))
                return (directory, path[(split + 1)..]);
        return null;
    }

    /// <summary>按 FM 扫描顺序追加旧表未收录的配置。旧包的图片索引未必按路径排序。</summary>
    internal static void ReadXml(string root, IReadOnlyList<BinImage> images, List<BinConfig> configs,
        List<BinMapping> mappings, CancellationToken token, IReadOnlyDictionary<string, string> roots = null)
    {
        var rows = Collect(root, images, configs, token, roots);
        mappings.EnsureCapacity(checked(mappings.Count + rows.Count));
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            mappings.Add(row);
        }
    }

    /// <summary>按扫描时的路径顺序接收图片，更新头像分类，返回可直接顺序写入索引的映射。</summary>
    internal static IReadOnlyCollection<BinMapping> ReadForConversion(string root, List<BinImage> images,
        List<BinConfig> configs, CancellationToken token, IReadOnlyDictionary<string, string> roots, bool lowMemory)
    {
        // 低内存模式直接查找已排序的图片列表，省去完整路径字典。
        var comparer = Comparer<BinImage>.Create((a, b) => Names.Compare(a.Path, b.Path));
        int Search(string path) => images.BinarySearch(new(path, 0, 0, 0), comparer);
        var rows = Collect(root, images, configs, token, roots, lowMemory ? Search : null);
        rows.ApplyPortraits(images, token);
        return rows;
    }

    // 跨目录选择时，roots 将逻辑目录映射到实际目录。
    private static XmlMappingTable Collect(string root, IReadOnlyList<BinImage> images, List<BinConfig> configs,
        CancellationToken token, IReadOnlyDictionary<string, string> roots, Func<string, int> exact = null)
    {
        var rows = new XmlMappingTable(configs.Count);
        var sources = exact == null ? new Dictionary<string, int>(images.Count, Names) : null;
        var alternatives = new Dictionary<string, int>(Names);
        exact ??= path => sources.TryGetValue(path, out int index) ? index : -1;
        Func<string, int> find = path =>
        {
            // 扩展名也可能是文件名的一部分。精确匹配优先，省略扩展名时先查 PNG，再查其他格式。
            int index = exact(path);
            if (index < 0) index = exact(path + ".png");
            if (index >= 0) return index;
            return alternatives.TryGetValue(path, out index) ? index : -1;
        };

        var folders = new HashSet<string>(Names);
        for (int i = 0; i < images.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            string name = images[i].Path;
            sources?.Add(name, i);
            if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                alternatives.TryAdd(Path.ChangeExtension(name, null), i);
            string folder = name[..(name.LastIndexOf('/') + 1)];
            while (folder.Length > 0 && folders.Add(folder))
            {
                if (roots?.ContainsKey(folder[..^1]) == true) break;
                folder = folder[..(folder.LastIndexOf('/', folder.Length - 2) + 1)];
            }
        }
        if (roots == null) folders.Add("");
        foreach (var config in configs) folders.Remove(config.Path[..(config.Path.LastIndexOf('/') + 1)]);
        // 同级目录按名称遍历，子目录的配置先于其父级登记。
        foreach (string folder in folders.OrderBy(f => f, Comparer<string>.Create(CompareFolders)))
        {
            token.ThrowIfCancellationRequested();
            string physical;
            if (roots == null) physical = Path.Combine(root, folder);
            else if (ResolveRoot(roots, folder) is { } source) physical = Path.Combine(source.Root, source.Relative);
            else throw new InvalidDataException($"Unknown source folder: {folder}");
            string file = Path.Combine(physical, "config.xml");
            if (!File.Exists(file)) continue;
            var stamp = Stamp.Read(file);
            if (stamp.Length == 0) continue;
            string directory = Path.GetFileName(Path.TrimEndingDirectorySeparator(physical));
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
                    int image = Resolve(folder, directory, from, find);
                    if (image < 0)
                    {
                        // 未安装的替代款不影响已安装图片。仍有未转换图片时，保留 FM 补查原件的机会。
                        if (from.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                            (hasUnpacked ??= Directory.EnumerateFiles(physical)
                                .Any(p => IsImage(p) && exact(folder + Path.GetFileName(p)) < 0)))
                            complete = false;
                        continue;
                    }
                    if (images[image].Path.LastIndexOf('/') + 1 != folder.Length) complete = false;
                    rows.Add(image, to);
                }
            }
            catch (XmlException)
            {
                // 语法损坏时不提交半组映射，交给游戏的原有扫描处理。
                rows.DiscardConfig();
                complete = false;
            }
            if (Stamp.Read(file) != stamp) throw new IOException($"Configuration changed during conversion: {file}");
            configs.Add(new BinConfig(folder + "config.xml", stamp.Length, stamp.Ticks, complete));
            rows.FinishConfig(images, token);
        }
        return rows;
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

    private static int Resolve(string folder, string directory, string from, Func<string, int> find)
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
        int result = find(folder + relative);
        if (result >= 0) return result;
        // 一些球场包把 config.xml 本身也放进了 images，from 仍保留 images/ 前缀。
        int slash = relative.IndexOf('/');
        if (slash < 0 || !Names.Equals(relative[..slash], directory)) return -1;
        return find(folder + relative[(slash + 1)..]);
    }
}
