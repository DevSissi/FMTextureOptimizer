using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SI.Core;
using MappingUtils = SI.Addressables.MappingUtils;
using AssetMappings = SI.Addressables.MappingUtils.AssetMappings;

namespace FMTextureOptimizer;

// FM 从 AssetID 打开图片，从 Mappings 查找资源。临时字典的键采用相对全路径，避免同名的头像和奖杯互相覆盖。
internal static class ConfigLoader
{
    internal static bool Apply(EnumerateLocalAssetsOp scan, string configFile, TextureMappings.Config config)
    {
        string root = Path.GetFullPath(scan.m_baseFolder);
        var entries = scan.m_entryList;
        var rule = new Il2CppSystem.Nullable<Il2CppSystem.ValueTuple<string, string, Il2CppStringArray, string, string>>();
        var byFile = new Dictionary<string, AssetMappings>(StringComparer.OrdinalIgnoreCase);
        foreach (var map in config.Rows)
        {
            string key = ResourceKey(map.To) ?? MappingUtils.ResolveMapping(map.To, configFile, ref rule);
            if (string.IsNullOrEmpty(key)) continue;
            if (!byFile.TryGetValue(map.Source, out var asset))
            {
                asset = new AssetMappings(TextureDirectoryIndex.GamePath(map.Source), 1);
                byFile.Add(map.Source, asset);
            }
            else if (asset.Mappings.Contains(key)) continue;
            asset.Mappings.Add(key);
        }
        foreach (var pair in byFile)
        {
            string relative = Path.GetRelativePath(root, pair.Key).Replace('\\', '/');
            entries[relative] = pair.Value;
        }
        return byFile.Count > 0;
    }

    // 常见格式在托管侧展开，避免对十几万张图片逐条跨越 IL2CPP 边界。其他规则交给本机 FM。
    private static string ResourceKey(string target)
    {
        const string prefix = "graphics/pictures/";
        if (!target.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parts = target[prefix.Length..].Split('/');
        if (parts.Length < 3 || parts[1].Length == 0) return null;
        string id = parts[1];
        return parts switch
        {
            ["person", _, "portrait"] when id.StartsWith("r-", StringComparison.Ordinal) => "newgen_" + id[2..],
            ["person", _, "portrait"] => "person_" + id,
            ["club", _, "logo"] => "club_" + id,
            ["comp", _, "logo" or "trophy"] => "comp_" + id,
            ["continent", _, "logo"] => "continent_" + id,
            ["nation", _, "logo"] => "nation_logo_" + id,
            ["flag", _, "logo"] => "nation_flag_" + id,
            ["team", _, "kits", _] => "kit2d_" + id + "_" + parts[3],
            ["team", _, "kit_textures", _] => "kit3d_" + id + "_" + parts[3],
            ["sleeves", "3d", _, "default" or "champion"] => "sleeves3d_" + parts[2] + "_" + parts[3],
            _ => null
        };
    }
}
