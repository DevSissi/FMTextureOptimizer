#nullable disable
using System;

namespace FMTextureOptimizer;

// 保留 XML 目标的语义。FM 用同一个 comp_* 查找两种资源，转播模块还需要单独查找赛事标志。
internal static class ResourceKeys
{
    internal static ResourceId Portrait(string id) => Person(id, false);
    internal static ResourceId PortraitIcon(string id) => Person(id, true);

    private static ResourceId Person(string id, bool icon)
    {
        bool generated = id.StartsWith("r-", StringComparison.Ordinal);
        if (generated) id = id[2..];
        // 转播预览有独立的 XML 目标，不能把图标登记为正图或虚构 FM 的资源键。
        return icon ? new(generated ? "newgen_icon" : "person_icon", id, "", "")
                    : Simple(generated ? "newgen" : "person", id);
    }

    internal static bool IsPortraitIcon(ResourceId resource) =>
        resource.Kind is "person_icon" or "newgen_icon" && resource.Variant == "";

    internal static bool IsPortrait(ResourceId resource) =>
        IsPortraitIcon(resource) || (resource.Kind is "person" or "newgen" && !string.IsNullOrEmpty(resource.GameKey));

    internal static ResourceId Club(string id) => Simple("club", id);
    internal static ResourceId Competition(string id) => Simple("comp", id);
    internal static ResourceId Trophy(string id) => new("trophy", id, "", "comp_" + id);
    internal static ResourceId Kit(string id, string variant, bool threeDimensional) =>
        Variant(threeDimensional ? "kit3d" : "kit2d", id, variant);

    private static ResourceId Simple(string kind, string id) => new(kind, id, "", kind + "_" + id);
    private static ResourceId Variant(string kind, string id, string variant) =>
        new(kind, id, variant, kind + "_" + id + "_" + variant);

    /// <summary>解析原始 XML 目标。GameKey 为空时交给游戏的 MappingUtils 解析。</summary>
    internal static ResourceId Parse(string target)
    {
        const string prefix = "graphics/pictures/";
        var unknown = new ResourceId("", "", "", "");
        if (!target.StartsWith(prefix, StringComparison.Ordinal)) return unknown;
        var parts = target[prefix.Length..].Split('/');
        if (parts.Length < 3 || parts[1].Length == 0) return unknown;
        var id = parts[1];
        return parts switch
        {
            ["person", _, "portrait"] => Portrait(id),
            ["person", _, "icon"] => PortraitIcon(id),
            ["club", _, "logo"] => Club(id),
            ["comp", _, "logo"] => Competition(id),
            ["comp", _, "trophy"] => Trophy(id),
            // 默认奖杯的末段是样式编号。保留原生解析，避免把样式误当赛事 UID。
            ["comp", "trophy", _] => new("trophy", "", parts[2], ""),
            ["continent", _, "logo"] => Simple("continent", id),
            ["nation", _, "logo"] => Simple("nation_logo", id),
            ["flag", _, "logo"] => Simple("nation_flag", id),
            ["team", _, "kits", _] => Kit(id, parts[3], false),
            ["team", _, "kit_textures", _] => Kit(id, parts[3], true),
            ["sleeves", "3d", _, "default" or "champion"] => Variant("sleeves3d", parts[2], parts[3]),
            _ => new(parts[0], id, string.Join("/", parts, 2, parts.Length - 2), "")
        };
    }

    // 旧配置中存在人名、alt 后缀等非数字编号。按原样登记，不能用来判定一张旧图已失效。
    internal static bool IsReliable(ResourceId resource)
    {
        if (string.IsNullOrEmpty(resource.Id)) return false;
        foreach (var c in resource.Id)
            if (c < '0' || c > '9') return false;
        if (IsPortraitIcon(resource)) return true;
        if (string.IsNullOrEmpty(resource.GameKey)) return false;
        return resource.Kind switch
        {
            "person" or "newgen" or "club" or "comp" or "trophy" or
            "continent" or "nation_logo" or "nation_flag" => resource.Variant == "",
            "kit2d" or "kit3d" => resource.Variant is "home" or "away" or "third" or "gk_home" or "gk_away" or "gk_third",
            "sleeves3d" => resource.Variant is "default" or "champion",
            _ => false
        };
    }
}
