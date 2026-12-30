using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SI.Core;
using MappingUtils = SI.Addressables.MappingUtils;
using AssetMappings = SI.Addressables.MappingUtils.AssetMappings;

namespace FMTextureOptimizer;

// FM 负责扫描外部图包和原生重定向，目录服务负责同一资源键在 BIN 之间的选取。
internal static class ConfigLoader
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private static bool Matches(BinConfig config, FileInfo xml) =>
        config.Complete && xml.Exists && config.SourceSize == xml.Length && config.ModifiedUtc == xml.LastWriteTimeUtc.Ticks;

    internal static bool CanSkip(string scanRoot, string folder)
    {
        var catalog = TextureApi.Discover(folder);
        if (catalog == null || TextureMappings.HasExtraLists(folder)) return false;
        var xml = new FileInfo(Path.Combine(folder, "config.xml"));
        string path = Path.GetRelativePath(catalog.Root, xml.FullName).Replace('\\', '/');
        if (!catalog.Packs.Any(pack => pack.Configs.Any(config => Names.Equals(path, config.Path) && Matches(config, xml))))
            return false;

        // 上层名单也能给子目录的图追加映射，保留原生扫描，稍后只移除已经由 BIN 提供的条目。
        string boundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scanRoot));
        while (!Names.Equals(folder, boundary))
        {
            folder = Path.GetDirectoryName(folder);
            if (folder == null || TextureMappings.HasExtraLists(folder) || File.Exists(Path.Combine(folder, "config.xml")))
                return false;
        }
        return true;
    }

    internal static int Apply(EnumerateLocalAssetsOp scan, string folder)
    {
        var catalog = TextureApi.Discover(folder);
        if (catalog == null || !Names.Equals(catalog.Root, folder)) return 0;
        string root = Path.GetFullPath(scan.m_baseFolder);
        foreach (var pack in catalog.Packs)
            ResolveMappings(scan, root, catalog, pack);

        RemovePackedMappings(scan, root, catalog);
        var entries = scan.m_entryList;
        string prefix = Path.GetRelativePath(root, folder).Replace('\\', '/');
        prefix = prefix == "." ? "" : prefix + "/";
        int count = 0;
        foreach (string key in catalog.GameKeys)
        {
            if (!catalog.TryResolve(key, out _)) continue;
            string alias = TextureDirectoryIndex.Alias(key);
            var asset = new AssetMappings(Path.GetFullPath(alias, folder), 1);
            asset.Mappings.Add(key);
            entries[prefix + alias] = asset;
            count++;
        }
        return count;
    }

    private static void ResolveMappings(EnumerateLocalAssetsOp scan, string root, TextureCatalog catalog, IBinSource pack)
    {
        for (int i = 0; i < pack.Configs.Count; i++)
        {
            var config = pack.Configs[i];
            var xml = new FileInfo(Path.Combine(catalog.Root, config.Path));
            string relative = Path.GetRelativePath(root, xml.DirectoryName);
            // 1.2 及更早的映射依赖原 XML。1.3 便携包也要让已经修改的原配置生效。
            if (TextureApi.Discover(xml.DirectoryName) != catalog ||
                (relative != "." && scan.IsExcluded(relative)) ||
                (pack is LegacyBin legacy && (legacy.Version < 2 || xml.Exists) && !Matches(config, xml)))
                catalog.ExcludeConfig(pack, i);
        }

        // 常见规则已由 ResourceKeys.Parse 写入索引，未知格式交给本机 FM 的规则表。
        int last = -1;
        string path = null;
        var rule = new Il2CppSystem.Nullable<Il2CppSystem.ValueTuple<string, string, Il2CppStringArray, string, string>>();
        for (int i = 0; i < pack.Mappings.Count; i++)
        {
            var mapping = pack.Mappings[i];
            if (!string.IsNullOrEmpty(mapping.Resource.GameKey)) continue;
            if (last != mapping.Config)
            {
                last = mapping.Config;
                path = Path.Combine(catalog.Root, pack.Configs[last].Path);
                rule = new();
            }
            string key = MappingUtils.ResolveMapping(mapping.Target, path, ref rule);
            if (!string.IsNullOrEmpty(key)) catalog.RegisterKey(key, pack, i);
        }
    }

    private static void RemovePackedMappings(EnumerateLocalAssetsOp scan, string root, TextureCatalog catalog)
    {
        var entries = scan.m_entryList;
        var paths = new Il2CppStringArray(entries.Count);
        entries.Keys.CopyTo(paths, 0);
        for (int i = 0; i < paths.Length; i++)
        {
            string name = paths[i];
            var asset = entries[name];
            string path = Path.GetFullPath(asset.AssetID, root);
            string relative = Path.GetRelativePath(catalog.Root, path);
            if (!catalog.TryGet(TextureQuery.ByPath(relative), out _)) continue;
            var mappings = asset.Mappings;
            for (int j = mappings.Count - 1; j >= 0; j--)
                if (catalog.TryResolve(mappings[j], out _)) mappings.RemoveAt(j);
            if (mappings.Count == 0) entries.Remove(name);
        }
    }
}
