using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SI.Core;
using MappingUtils = SI.Addressables.MappingUtils;
using AssetMappings = SI.Addressables.MappingUtils.AssetMappings;

namespace FMTextureOptimizer;

// FM 负责扫描外部图包和原生重定向，目录服务负责同一资源键在 BIN 之间的选取。
internal static class ConfigLoader
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static bool CanSkip(string scanRoot, string folder)
    {
        var catalog = TextureApi.Discover(folder);
        if (catalog == null || !catalog.CanSkipConfig(new FileInfo(Path.Combine(folder, "config.xml"))) ||
            TextureMappings.HasExtraLists(folder)) return false;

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
        bool IncludeFolder(string directory)
        {
            string relative = Path.GetRelativePath(root, directory);
            return TextureApi.Discover(directory) == catalog && (relative == "." || !scan.IsExcluded(relative));
        }

        // 常见键已由 ResourceKeys 解析，未知目标沿用 FM 当前配置的原生规则。
        string previous = null, path = null;
        var rule = new Il2CppSystem.Nullable<Il2CppSystem.ValueTuple<string, string, Il2CppStringArray, string, string>>();
        string ResolveKey(string target, string config)
        {
            if (previous != config)
            {
                previous = config;
                path = Path.Combine(catalog.Root, config);
                rule = new();
            }
            return MappingUtils.ResolveMapping(target, path, ref rule);
        }
        catalog.RefreshMappings(IncludeFolder, ResolveKey);

        var entries = scan.m_entryList;
        string prefix = Path.GetRelativePath(root, folder).Replace('\\', '/');
        prefix = prefix == "." ? "" : prefix + "/";
        RemovePackedMappings(scan, root, catalog, prefix);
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

    private static void RemovePackedMappings(EnumerateLocalAssetsOp scan, string root, TextureCatalog catalog, string prefix)
    {
        var entries = scan.m_entryList;
        string aliases = prefix + TextureArchive.FolderName + "/";
        var paths = new Il2CppStringArray(entries.Count);
        entries.Keys.CopyTo(paths, 0);
        for (int i = 0; i < paths.Length; i++)
        {
            string name = paths[i];
            var asset = entries[name];
            // 同一轮枚举可能再次扫描已有目录，清掉上次登记且已经失效的虚拟地址。
            if (name.StartsWith(aliases, StringComparison.Ordinal) && asset.Mappings.Count == 1)
            {
                string key = asset.Mappings[0];
                if (name == prefix + TextureDirectoryIndex.Alias(key))
                {
                    if (!catalog.TryResolve(key, out _)) entries.Remove(name);
                    continue;
                }
            }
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
