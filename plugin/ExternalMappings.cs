using System.Xml;
using Stamp = FMTextureOptimizer.TextureMappings.Stamp;

namespace FMTextureOptimizer;

internal sealed partial class TextureCatalog
{
    private sealed class ConfigFile
    {
        internal readonly List<(int Pack, int Config)> Sources = new();
        internal Replacement Cached;
    }

    private sealed class Replacement
    {
        internal readonly string Path;
        internal readonly Stamp Stamp;
        internal readonly Dictionary<int, List<(int Image, string Target)>> Rows = new();
        internal readonly HashSet<string> Subfolders = new(StringComparer.OrdinalIgnoreCase);
        internal bool Complete = true;

        internal Replacement(string path, Stamp stamp) => (Path, Stamp) = (path, stamp);
    }

    // 发布后只读。候选枚举跨越下一次扫描时，仍使用开始枚举时的映射和目标。
    private sealed class MappingIndex
    {
        internal readonly Dictionary<string, Hit> Keys = new(StringComparer.Ordinal);
        internal Dictionary<(string Kind, string Id), Hit> Icons;
        internal readonly List<BinMapping> External = new();
        internal readonly List<Replacement> Replacements = new();
        internal readonly HashSet<(int Pack, int Config)> Excluded = new();
        internal readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase);
        internal readonly bool Resolved;

        internal MappingIndex(bool resolved) => Resolved = resolved;

        internal bool Matches(MappingIndex other) => other != null && Resolved == other.Resolved &&
            Replacements.SequenceEqual(other.Replacements) && Excluded.SetEquals(other.Excluded) &&
            Blocked.SetEquals(other.Blocked);
    }

    private readonly Dictionary<string, ConfigFile> configs = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> folders;
    private Dictionary<string, Hit> alternatives;

    private bool Matches(ConfigFile file, Stamp stamp) => file.Sources.Count != 0 && file.Sources.All(source =>
    {
        var config = packs[source.Pack].Configs[source.Config];
        return config.SourceSize == stamp.Length && config.ModifiedUtc == stamp.Ticks;
    });

    // 由 FM 告知新出现的配置目录，不为寻找新增 XML 而遍历整棵图库。
    internal bool CanSkipConfig(FileInfo xml)
    {
        if (!xml.Exists) return false;
        string path = Path.GetRelativePath(Root, xml.FullName).Replace('\\', '/');
        lock (configs)
        {
            if (!configs.TryGetValue(path, out var file))
            {
                // FM 还会扫描未转换的图库。只有包内路径可达的新配置才需要额外解析。
                if (folders == null)
                {
                    folders = new(StringComparer.OrdinalIgnoreCase) { "" };
                    foreach (string name in paths.Keys) TextureMappings.AddFolders(folders, name);
                }
                if (!folders.Contains(path[..(path.LastIndexOf('/') + 1)])) return false;
                configs.Add(path, new());
                return false;
            }
            if (file.Sources.Count == 0 || file.Sources.Any(s => !packs[s.Pack].Configs[s.Config].Complete))
                return false;

            // 完整配置先读到底再决定是否放行 FM，避免截断文件中的前几行进入原生地址表。
            var replacement = ReadReplacement(path, xml, file);
            return replacement?.Complete ?? true;
        }
    }

    /// <summary>在根目录扫描结束时按配置整体替换。目录筛选接收绝对路径，未知目标可交给 FM 解析。</summary>
    internal void RefreshMappings(Func<string, bool> includeFolder, Func<string, string, string> resolveKey)
    {
        lock (configs)
        {
            var next = new MappingIndex(resolveKey != null);
            foreach (var (path, file) in configs)
            {
                string full = Path.Combine(Root, path);
                string folder = Path.GetDirectoryName(full);
                if (!includeFolder(folder))
                {
                    next.Excluded.UnionWith(file.Sources);
                    continue;
                }
                var xml = new FileInfo(full);
                var replacement = ReadReplacement(path, xml, file);
                if (replacement != null)
                {
                    next.Replacements.Add(replacement);
                    next.Excluded.UnionWith(file.Sources);
                    foreach (string subfolder in replacement.Subfolders)
                        if (!includeFolder(Path.GetFullPath(subfolder, Root))) next.Blocked.Add(subfolder);
                }
                else
                {
                    // 早期旧包没有可独立使用的映射。原配置缺失、失效或未完整收录时仍依赖 FM。
                    foreach (var source in file.Sources)
                    {
                        if (packs[source.Pack] is not LegacyBin { Version: < 2 } legacy) continue;
                        var config = legacy.Configs[source.Config];
                        if (!config.Complete || !xml.Exists || config.SourceSize != xml.Length ||
                            config.ModifiedUtc != xml.LastWriteTimeUtc.Ticks) next.Excluded.Add(source);
                    }
                }
            }

            lock (paths)
                if (next.Matches(current)) return;
            BuildIndex(next, resolveKey);
            lock (paths) current = next;
        }
    }

    private Replacement ReadReplacement(string path, FileInfo xml, ConfigFile file)
    {
        var previous = file.Cached;
        file.Cached = null;
        try
        {
            if (!xml.Exists || xml.Length == 0) return null;
            var stamp = new Stamp(xml.Length, xml.LastWriteTimeUtc.Ticks);
            if (Matches(file, stamp)) return null;
            if (previous?.Stamp == stamp) return file.Cached = previous;

            string folder = path[..(path.LastIndexOf('/') + 1)];
            string directory = xml.Directory.Name;
            var result = new Replacement(path, stamp);
            Func<string, Hit?> exact = name => paths.TryGetValue(name, out var hit) ? hit : null;
            Func<string, Hit?> alternative = Alternative;
            bool valid = TextureMappings.ReadConfig(xml.FullName, (from, to) =>
            {
                Hit? hit = TextureMappings.Resolve(folder, directory, from, exact, alternative);
                if (hit == null)
                {
                    result.Complete = false;
                    return;
                }
                string image = packs[hit.Value.Pack].Images[hit.Value.Row].Path;
                int split = image.LastIndexOf('/') + 1;
                if (split != folder.Length)
                {
                    result.Complete = false;
                    result.Subfolders.Add(image[..(split - 1)]);
                }
                // 同名图片保留全部版本，稍后按原包顺序登记，损坏时仍可逐级回退。
                for (; hit is Hit item; hit = item.Lower?.Value)
                {
                    if (!result.Rows.TryGetValue(item.Pack, out var rows)) result.Rows.Add(item.Pack, rows = new());
                    rows.Add((item.Row, to));
                }
            });
            if (!valid || Stamp.Read(xml.FullName) != stamp) return null;
            return file.Cached = result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            // 文件可能正被外部工具改写。本次回退包内配置，下一次扫描重新尝试。
            return null;
        }
    }

    private Hit? Alternative(string path)
    {
        if (alternatives == null)
        {
            alternatives = new(StringComparer.OrdinalIgnoreCase);
            for (int p = packs.Length - 1; p >= 0; p--)
                foreach (var image in packs[p].Images)
                    if (!image.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                        alternatives.TryAdd(Path.ChangeExtension(image.Path, null), paths[image.Path]);
        }
        return alternatives.TryGetValue(path, out var hit) ? hit : null;
    }

    private MappingIndex BuildIndex(MappingIndex index, Func<string, string, string> resolveKey)
    {
        index.Keys.EnsureCapacity(packs.Sum(p => p.Mappings.Count));
        index.External.EnsureCapacity(index.Replacements.Sum(r => r.Rows.Values.Sum(rows => rows.Count)));
        void Register(Hit hit, BinMapping map, string path)
        {
            var resource = map.Resource;
            string key = resource.GameKey;
            if (string.IsNullOrEmpty(key))
            {
                if (ResourceKeys.IsPortraitIcon(resource))
                    Add(index.Icons ??= new(), (resource.Kind, resource.Id), hit);
                key = resolveKey?.Invoke(map.Target, path);
            }
            if (!string.IsNullOrEmpty(key)) Add(index.Keys, key, hit);
        }

        for (int p = 0; p < packs.Length; p++)
        {
            var pack = packs[p];
            // 合并包允许多份同名配置，新映射只在最后一个位置登记一次。
            var changes = new List<(int Position, Replacement File)>();
            foreach (var replacement in index.Replacements)
            {
                if (!replacement.Rows.ContainsKey(p)) continue;
                int position = pack.Configs.Count;
                foreach (var source in configs[replacement.Path].Sources)
                    if (source.Pack == p) position = source.Config;
                changes.Add((position, replacement));
            }

            int i = 0;
            void RegisterBefore(int position)
            {
                for (; i < pack.Mappings.Count; i++)
                {
                    var map = pack.Mappings[i];
                    if (map.Config >= position) break;
                    if (index.Excluded.Count == 0 || !index.Excluded.Contains((p, map.Config)))
                        Register(new(p, i), map, pack.Configs[map.Config].Path);
                }
            }

            foreach (var (config, replacement) in changes.OrderBy(c => c.Position))
            {
                RegisterBefore(config);
                // 与转换时一致，按图片路径排序，同一路径保留 XML 行序，重名版本后者优先。
                foreach (var (image, target) in replacement.Rows[p]
                    .OrderBy(r => pack.Images[r.Image].Path, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Image))
                {
                    if (index.Blocked.Count != 0)
                    {
                        string name = pack.Images[image].Path;
                        int slash = name.LastIndexOf('/');
                        if (slash >= 0 && index.Blocked.Contains(name[..slash])) continue;
                    }
                    var row = new BinMapping(image, config, target, ResourceKeys.Parse(target));
                    // 负行号引用内存表，正行号和零仍直接引用 BIN，避免复制未变的映射。
                    Register(new(p, ~index.External.Count), row, replacement.Path);
                    index.External.Add(row);
                }
            }
            RegisterBefore(pack.Configs.Count);
        }
        return index;
    }
}
