using System.Text.Json;

namespace FMTextureOptimizer;

// 游戏的扫描线程和纹理加载线程共用优化包索引。文件句柄只读，解码缓冲区仍由主线程独占。
internal sealed class TextureDirectoryIndex : IDisposable
{
    private sealed class Pack
    {
        internal readonly TextureArchive Archive;
        internal readonly TextureMappings Maps;
        internal readonly bool Defer;
        internal Pack(TextureArchive archive, TextureMappings maps)
        {
            Archive = archive;
            Maps = maps;
            // 一部分 XML 已移除时也必须保持完整图包的顺序。不能先上所有现存配置，再补缺失的早期配置。
            Defer = maps?.Portable == true && maps.Configurations.Any(pair => !File.Exists(pair.Key));
        }
    }
    private readonly Dictionary<string, Pack> resolved = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TextureArchive> opened = new();
    private readonly Action<string> info;
    private readonly Action<string> warn;

    internal TextureDirectoryIndex(Action<string> info, Action<string> warn)
    {
        this.info = info;
        this.warn = warn;
    }

    // FM 在调用纹理提供器之前就会筛掉 .jpeg、.jfif、.webp。借用转换器保留目录作为虚拟路径，
    // 即使 a.webp 与 a.webp.png 同时存在也不会重名；磁盘和索引保持原始扩展名。
    internal static string GamePath(string source)
    {
        if (source.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
            source.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) return source;
        return Path.Combine(Path.GetDirectoryName(source), TextureArchive.FolderName, Path.GetFileName(source) + ".png");
    }

    internal bool Locate(string source, out TextureArchive archive, out ImageEntry image)
    {
        archive = null;
        image = default;
        if (string.IsNullOrEmpty(source) || !TextureMappings.IsImage(source) ||
            !Path.IsPathFullyQualified(source)) return false;
        string path = source.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        string directory = Path.GetDirectoryName(path);
        if (directory == null) return false;
        if (TextureArchive.IsCurrentFolder(directory) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            string file = Path.GetFileNameWithoutExtension(path);
            if (!TextureMappings.IsImage(file)) return false;
            directory = Path.GetDirectoryName(directory);
            path = Path.Combine(directory, file);
        }
        var pack = Get(directory);
        archive = pack?.Archive;
        return archive != null && archive.Find(path, out image) &&
               (pack.Maps == null || pack.Maps.IsCurrent(image.Source));
    }

    internal bool TryConfig(string scanRoot, string folder, out bool defer, out TextureMappings.Config config)
    {
        config = null;
        folder = Path.TrimEndingDirectorySeparator(folder);
        var pack = Get(folder);
        defer = pack?.Defer == true;
        if (pack?.Maps == null || !pack.Maps.TryConfig(Path.Combine(folder, "config.xml"), out config) ||
            TextureMappings.HasExtraLists(folder)) return false;

        // FM 还会向扫描根回溯祖先名单。例如父 XML 可将子目录的一张图片同时映射到另一个人物。
        // 只有当前组的文件名与已优化包的祖先配置互不重叠，才能确定仅靠这一组就能完整还原。
        string boundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scanRoot));
        var parent = folder;
        while (!parent.Equals(boundary, StringComparison.OrdinalIgnoreCase))
        {
            parent = Path.GetDirectoryName(parent);
            if (parent == null || TextureMappings.HasExtraLists(parent)) return false;
            string xml = Path.Combine(parent, "config.xml");
            if (!File.Exists(xml)) continue;
            if (!pack.Maps.TryConfig(xml, out var ancestor)) return false;
            foreach (var map in ancestor.Rows)
                if (pack.Archive.Find(Path.Combine(folder, Path.GetFileName(map.Source)), out _)) return false;
        }
        return true;
    }

    internal IReadOnlyList<KeyValuePair<string, TextureMappings.Config>> DeferredConfigs(string scanRoot, string directory)
    {
        var empty = Array.Empty<KeyValuePair<string, TextureMappings.Config>>();
        if (!Directory.Exists(Path.Combine(directory, TextureArchive.FolderName))) return empty;
        var pack = Get(directory);
        if (pack?.Defer != true) return empty;
        var deferred = new List<KeyValuePair<string, TextureMappings.Config>>();
        foreach (var pair in pack.Maps.Configurations)
        {
            string folder = Path.GetDirectoryName(pair.Key);
            // 同一目录树有多份独立纹理包时，上级包不能覆盖下级包的选取范围。
            if (Get(folder) != pack) continue;
            if (!File.Exists(pair.Key) || TryConfig(scanRoot, folder, out _, out _)) deferred.Add(pair);
        }
        return deferred;
    }

    private Pack Get(string directory)
    {
        lock (resolved)
        {
            return resolved.TryGetValue(directory, out var pack) ? pack : Resolve(directory);
        }
    }

    private Pack Resolve(string directory)
    {
        var visited = new List<string>();
        Pack pack = null;
        for (var root = directory; root != null; root = Path.GetDirectoryName(root))
        {
            if (resolved.TryGetValue(root, out pack)) break;
            visited.Add(root);
            var folder = TextureArchive.SelectFolder(root);
            try
            {
                var attributes = new DirectoryInfo(folder).Attributes;
                if (attributes == (FileAttributes)(-1)) continue;
                if ((attributes & FileAttributes.Directory) == 0)
                    throw new InvalidDataException("Expected a pack directory.");
                // 最近的优化包目录划定覆盖范围。缺图或损坏时交回游戏，不让上层旧包把失效项补上。
                pack = Open(root, folder);
                opened.Add(pack.Archive);
                info($"Pack opened: {folder} entries={pack.Archive.Count} configs={pack.Maps?.ConfigCount ?? 0}");
            }
            catch (Exception error)
            {
                warn($"Pack unavailable: {folder}. Using original images. {error.Message}");
            }
            break;
        }
        foreach (string item in visited) resolved[item] = pack;
        return pack;
    }

    private static Pack Open(string root, string directory)
    {
        var archive = new TextureArchive(directory, root);
        try
        {
            bool current = TextureArchive.IsCurrentFolder(directory);
            string manifest = Path.Combine(directory, "manifest.json");
            // 旧版双文件优化包只替代纹理解码。新优化包缺少任一部件则整包交还 FM。
            if (!current && !File.Exists(manifest) && !File.Exists(Path.Combine(directory, "maps.tsv")))
                return new(archive, null);
            if (!File.Exists(Path.Combine(directory, current ? "mappings.tsv" : "maps.tsv")))
                throw new InvalidDataException("Missing texture mappings.");
            using var document = JsonDocument.Parse(File.ReadAllBytes(manifest));
            var data = document.RootElement;
            int version = data.GetProperty("version").GetInt32();
            if (data.GetProperty("format").GetString() != (current ? TextureArchive.FolderName : "FacePackLab") ||
                !(version == 1 || current && version == 2) ||
                data.GetProperty("codec").GetString() != "bc3zstd" ||
                !data.GetProperty("complete").GetBoolean() ||
                data.GetProperty("imageCount").GetInt32() != archive.Count)
                throw new InvalidDataException("Unknown or incomplete pack manifest.");
            var selected = data.GetProperty("selection").EnumerateArray()
                .Select(value => value.GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                string relative = Path.GetRelativePath(root, entry.Source);
                int slash = relative.IndexOf(Path.DirectorySeparatorChar);
                if (!selected.Contains(slash < 0 ? "." : relative[..slash]))
                    throw new InvalidDataException("Unexpected source outside the selected folders.");
            }
            var maps = TextureMappings.Load(root, directory, version, archive.Count,
                path => archive.Find(path, out var image) ? image.Source : null, CancellationToken.None);
            return new(archive, maps);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (resolved)
        {
            foreach (var item in opened) item.Dispose();
            opened.Clear();
            resolved.Clear();
        }
    }
}
