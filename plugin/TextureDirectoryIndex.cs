namespace FMTextureOptimizer;

// FM 只认 PNG/JPG 路径。用资源键生成虚拟 PNG，避免不同包的同名源图在 FM 的路径表里互相覆盖。
internal static class TextureDirectoryIndex
{
    internal static string Alias(string gameKey) =>
        TextureArchive.FolderName + "/" + Uri.EscapeDataString(gameKey) + ".png";

    private static bool TryAlias(string path, out TextureCatalog catalog, out string gameKey)
    {
        catalog = null;
        gameKey = null;
        string directory = Path.GetDirectoryName(path);
        if (directory == null || !TextureArchive.IsCurrentFolder(directory) ||
            !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return false;
        string root = Path.GetDirectoryName(directory);
        catalog = TextureApi.Discover(root);
        if (catalog == null || !root.Equals(catalog.Root, StringComparison.OrdinalIgnoreCase)) return false;
        gameKey = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(path));
        return true;
    }

    internal static bool TryResolveAlias(string absolutePath, out TextureInfo info)
    {
        info = default;
        return TryAlias(absolutePath, out var catalog, out var key) && catalog.TryResolve(key, out info);
    }

    private static string FindOriginal(TextureCatalog catalog, TextureQuery query)
    {
        foreach (var image in catalog.Candidates(query, includeDamaged: true))
        {
            string name = image.RelativePath;
            if (!name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) continue;
            string source = Path.GetFullPath(name, catalog.Root);
            if (File.Exists(source)) return source;
        }
        return null;
    }

    // 原生名单、未完整收录的 XML 和旧双文件包仍由 FM 传入原始路径。
    internal static bool TryLoad(string path, out UnityEngine.Texture2D texture, out TextureInfo info, out string original)
    {
        texture = null;
        info = default;
        original = null;
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !TextureMappings.IsImage(path)) return false;
        if (TryAlias(path, out var catalog, out var key))
        {
            var query = TextureQuery.ByKey(key);
            if (catalog.TryLoadOwned(query, out texture, out info)) return true;
            original = FindOriginal(catalog, query);
            return false;
        }
        catalog = TextureApi.Discover(Path.GetDirectoryName(path));
        if (catalog == null) return false;
        var relative = TextureQuery.ByPath(Path.GetRelativePath(catalog.Root, path));
        return catalog.TryLoadOwned(relative, out texture, out info) ||
            FmuTrophyLinks.TryLoad(catalog, relative, path, out texture, out info);
    }
}
