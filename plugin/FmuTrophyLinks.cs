using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using UnityEngine;

namespace FMTextureOptimizer;

// FMU 借用大洲标志槽显示奖杯。槽位随皮肤切换，只在 FM 请求外部链接时核对当前 XML。
internal static class FmuTrophyLinks
{
    private const string Prefix = "FMU Trophy Links/t";

    internal static bool TryLoad(TextureCatalog catalog, TextureQuery relative, string path,
        out Texture2D texture, out TextureInfo info)
    {
        texture = null;
        info = default;
        if (!relative.Value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ||
            !relative.Value.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
            !TextureApi.IsMainThread || catalog.Candidates(relative, includeDamaged: true).Any()) return false;

        string id = relative.Value[Prefix.Length..^4];
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long uid) ||
            !catalog.TryGet(TextureQuery.Trophy(uid), out var trophy) ||
            trophy.Target != $"graphics/pictures/comp/{id}/trophy" ||
            !trophy.RelativePath.Equals($"pictures/Trophies/{id}.png", StringComparison.OrdinalIgnoreCase)) return false;

        // 赛事标志和奖杯共用 comp_*。只加载核对过的这一条，失败后不能借用另一张同号图片。
        if (!MatchesWebP(path, trophy.Source.Images[trophy.ImageIndex]) ||
            !IsEnabled(Path.Combine(Path.GetDirectoryName(path), "config.xml"), id) ||
            !TextureApi.TryLoadOwned(trophy, out texture)) return false;
        info = trophy;
        return true;
    }

    private static bool MatchesWebP(string path, BinImage image)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length != image.SourceSize || file.LastWriteTimeUtc.Ticks != image.ModifiedUtc)
            return false;

        // 原生提供器可解码正常 PNG，只有实际为 WebP 的链接需要借用奖杯帧。
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        Span<byte> header = stackalloc byte[12];
        if (source.Read(header) != header.Length || !header[..4].SequenceEqual("RIFF"u8) ||
            !header[8..].SequenceEqual("WEBP"u8)) return false;
        if (image.SourceHash == null) return true;
        source.Position = 0;
        using var sha = SHA256.Create();
        return sha.ComputeHash(source).AsSpan().SequenceEqual(image.SourceHash);
    }

    private static bool IsEnabled(string path, string id)
    {
        if (!File.Exists(path)) return false;
        string from = "t" + id, to = $"graphics/pictures/continent/{id}/logo";
        using var xml = XmlReader.Create(path);
        if (xml.MoveToContent() != XmlNodeType.Element || xml.Name != "record") return false;
        bool maps = false, matched = false;
        while (xml.Read())
        {
            if (xml.NodeType != XmlNodeType.Element) continue;
            if (xml.Depth == 1) maps = xml.Name == "list" && xml.GetAttribute("id") == "maps";
            if (!maps || xml.Depth != 2 || xml.Name != "record") continue;
            bool source = xml.GetAttribute("from") == from, target = xml.GetAttribute("to") == to;
            if (source != target || (source && matched)) return false;
            matched |= source;
        }
        return matched;
    }
}
