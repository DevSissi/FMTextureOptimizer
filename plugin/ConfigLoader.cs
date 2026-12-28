using SI.Core;
using AssetMappings = SI.Addressables.MappingUtils.AssetMappings;

namespace FMTextureOptimizer;

// 游戏已按原顺序发现当前目录。只有整组映射均能确认时才替代 ParseConfigFolder，仍由 FM 生成 LocalPathIndex。
internal static class ConfigLoader
{
    internal static bool Apply(EnumerateLocalAssetsOp scan, string directory, TextureArchive archive,
                               TextureMappings.Config config)
    {
        var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        var byFile = new Dictionary<string, AssetMappings>(StringComparer.OrdinalIgnoreCase);
        foreach (var map in config.Rows)
        {
            if (map.To.EndsWith("/icon", StringComparison.Ordinal)) continue;
            var key = ResourceKey(map.To);
            if (key == null || !archive.Find(Path.Combine(directory, map.From + ".png"), out var entry))
                return false;
            string name = Path.GetFileNameWithoutExtension(entry.Source);
            if (byKey.TryGetValue(key, out var previous))
            {
                // 同一键对应不同图片时依赖原目录的枚举顺序，避免按 XML 的顺序重排。
                if (previous != name) return false;
                continue;
            }
            byKey.Add(key, name);
            if (!byFile.TryGetValue(name, out var asset))
            {
                asset = new AssetMappings(entry.Source.Normalize(), 1);
                byFile.Add(name, asset);
            }
            asset.Mappings.Add(key);
        }
        if (byFile.Count == 0) return false;
        var entries = scan.m_entryList;
        foreach (var pair in byFile) entries[pair.Key] = pair.Value;
        return true;
    }

    // 仅展开能与 FM27 资源规则一一对应的标准写法。未知类型和特殊包使用 FM 自带的映射逻辑。
    private static string ResourceKey(string target)
    {
        const string prefix = "graphics/pictures/";
        if (!target.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parts = target[prefix.Length..].Split('/');
        if (parts.Length < 2) return null;
        string id = parts[1];
        if (parts[0] == "person" && id.StartsWith("r-", StringComparison.Ordinal) &&
            parts.Length == 3 && parts[2] == "portrait" && Digits(id[2..])) return "newgen_" + id[2..];
        if (!Digits(id)) return null;
        return parts switch
        {
            ["person", _, "portrait"] => "person_" + id,
            ["club", _, "logo"] => "club_" + id,
            ["comp", _, "logo" or "trophy"] => "comp_" + id,
            ["continent", _, "logo"] => "continent_" + id,
            ["nation", _, "logo"] => "nation_logo_" + id,
            ["flag", _, "logo"] => "nation_flag_" + id,
            ["team", _, "kits", "home" or "away" or "third"] => "kit2d_" + id + "_" + parts[3],
            ["team", _, "kit_textures", "home" or "away" or "third"] => "kit3d_" + id + "_" + parts[3],
            _ => null
        };
    }

    private static bool Digits(string value) => value.Length > 0 && value.All(c => c is >= '0' and <= '9');
}
