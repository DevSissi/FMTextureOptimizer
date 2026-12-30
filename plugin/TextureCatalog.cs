using System.Globalization;

namespace FMTextureOptimizer;

/// <summary>按包内路径、FM 资源键或带语义的编号定位纹理。路径相对于转换时选择的根目录。</summary>
public readonly struct TextureQuery
{
    internal string Value { get; }
    internal string Kind { get; }
    internal bool IsPath { get; }
    internal bool IsIcon { get; }

    private TextureQuery(string value, string kind = null, bool path = false, bool icon = false) =>
        (Value, Kind, IsPath, IsIcon) = (value, kind, path, icon);

    private static TextureQuery Resource(ResourceId resource) => ResourceKeys.IsPortraitIcon(resource)
        ? new(resource.Id, resource.Kind, icon: true) : new(resource.GameKey, resource.Kind);
    private static string Id(long uid) => uid.ToString(CultureInfo.InvariantCulture);

    public static TextureQuery ByPath(string relativePath) => new(relativePath?.Replace('\\', '/'), path: true);
    public static TextureQuery ByKey(string gameKey) => new(gameKey);
    public static TextureQuery Player(long uid) => Resource(ResourceKeys.Portrait(Id(uid)));
    public static TextureQuery Newgen(long uid) => Resource(ResourceKeys.Portrait("r-" + Id(uid)));
    public static TextureQuery PlayerIcon(long uid) => Resource(ResourceKeys.PortraitIcon(Id(uid)));
    public static TextureQuery NewgenIcon(long uid) => Resource(ResourceKeys.PortraitIcon("r-" + Id(uid)));
    public static TextureQuery Club(long uid) => Resource(ResourceKeys.Club(Id(uid)));
    public static TextureQuery Competition(long uid) => Resource(ResourceKeys.Competition(Id(uid)));
    public static TextureQuery Trophy(long uid) => Resource(ResourceKeys.Trophy(Id(uid)));

    /// <summary>球衣款式使用 XML 中的原名，例如 home、away、third 或 gk_home。</summary>
    public static TextureQuery Kit(long uid, string variant, bool threeDimensional = false) =>
        Resource(ResourceKeys.Kit(Id(uid), variant, threeDimensional));
}

/// <summary>一次查询实际命中的索引记录。按路径查询时没有指定 XML 映射，GameKey 和 Target 为空。</summary>
public readonly struct TextureInfo
{
    internal IBinSource Source { get; }
    internal int ImageIndex { get; }
    internal int MappingIndex { get; }
    internal int FrameIndex => Source.Images[ImageIndex].Frame;
    internal BinFrame Frame => Source.Frames[FrameIndex];
    // BC1 只存不透明图。即使没有头像标记，也不能把颜色块当作 BC3 的透明度采样。
    internal PortraitKind Portrait => Frame.IsBc1 ? PortraitKind.FullCard : Source.Images[ImageIndex].Portrait;

    public string BinPath => Source.FilePath;
    public string RelativePath => Source.Images[ImageIndex].Path;
    public string GameKey { get; }
    public string Target => MappingIndex < 0 ? null : Source.Mappings[MappingIndex].Target;
    public int Width => Frame.Width;
    public int Height => Frame.Height;
    public int MipCount => Frame.MipCount;

    internal TextureInfo(IBinSource source, int image, int mapping, string key) =>
        (Source, ImageIndex, MappingIndex, GameKey) = (source, image, mapping, key);
}

// 每个扫描根只维护一套索引。大多数键只有一张图，只有重名时才分配指向旧记录的节点。
internal sealed class TextureCatalog : IDisposable
{
    private readonly record struct Hit(int Pack, int Row, Previous Lower = null);
    private sealed class Previous
    {
        internal readonly Hit Value;
        internal Previous(Hit value) => Value = value;
    }

    private readonly IBinSource[] packs;
    private readonly Dictionary<string, Hit> paths;
    private readonly Dictionary<string, Hit> keys;
    private Dictionary<(string Kind, string Id), Hit> icons;
    private readonly HashSet<(IBinSource Source, int Config)> excluded = new();
    private readonly HashSet<(IBinSource Source, int Frame)> damaged = new();
    private bool disposed;

    internal string Root { get; }
    internal IReadOnlyList<IBinSource> Packs => packs;
    internal IEnumerable<string> GameKeys { get { lock (keys) return keys.Keys.ToArray(); } }

    private TextureCatalog(string root, IBinSource[] sources)
    {
        Root = root;
        packs = sources;
        paths = new(packs.Sum(p => p.Images.Count), StringComparer.OrdinalIgnoreCase);
        keys = new(packs.Sum(p => p.Mappings.Count), StringComparer.Ordinal);
        for (int p = 0; p < packs.Length; p++)
        {
            var pack = packs[p];
            for (int i = 0; i < pack.Images.Count; i++)
                Add(paths, pack.Images[i].Path, new(p, i));
            for (int i = 0; i < pack.Mappings.Count; i++)
            {
                var resource = pack.Mappings[i].Resource;
                // 预览图的 XML 语义独立于完整头像。只给实际有图标的包建表，不向 FM 虚构资源键。
                if (!string.IsNullOrEmpty(resource.GameKey)) Add(keys, resource.GameKey, new(p, i));
                else if (ResourceKeys.IsPortraitIcon(resource)) Add(icons ??= new(), (resource.Kind, resource.Id), new(p, i));
            }
        }
    }

    /// <summary>只打开指定根目录下的一层图包，损坏的包不影响同级其他包。没有有效包时返回 null。</summary>
    internal static TextureCatalog Open(string root, Action<string> info, Action<string> warn)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string folder = TextureArchive.SelectFolder(root);
        if (!Directory.Exists(folder)) return null;
        var files = Directory.GetFiles(folder, "*.bin", new EnumerationOptions
        {
            AttributesToSkip = 0, MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = false
        });
        Array.Sort(files, BinOrder.Compare);
        var sources = new List<IBinSource>(files.Length);
        try
        {
            foreach (string path in files)
            {
                try
                {
                    // 旧包的数据文件名固定，只能作为底包。改名为 textures.bin 的独立新包仍按文件名排序。
                    bool legacy = path.Equals(TextureArchive.DataPath(folder), StringComparison.OrdinalIgnoreCase)
                        && File.Exists(Path.Combine(folder, "index.tsv")) && !BinHeader.MatchesMagic(path);
                    IBinSource source = legacy ? LegacyBin.Open(folder) : BinFile.Open(path);
                    if (legacy) sources.Insert(0, source);
                    else sources.Add(source);
                    info($"Pack opened: {path} entries={source.Images.Count} configs={source.Configs.Count} mappings={source.Mappings.Count}");
                }
                catch (Exception error)
                {
                    warn($"Pack unavailable: {path}. {error.Message}");
                }
            }
            return sources.Count == 0 ? null : new(root, sources.ToArray());
        }
        catch
        {
            foreach (var source in sources) source.Dispose();
            throw;
        }
    }

    private static void Add<TKey>(Dictionary<TKey, Hit> index, TKey key, Hit hit)
    {
        if (!index.TryAdd(key, hit)) index[key] = Insert(index[key], hit);
    }

    // 原生 FM 解析出的别名可能晚于其他包的登记。优先级取决于包名和原始排列，不能取决于回调时间。
    private static Hit Insert(Hit current, Hit added)
    {
        if (added.Pack > current.Pack || (added.Pack == current.Pack && added.Row > current.Row))
            return added with { Lower = new(current) };
        if (added.Pack == current.Pack && added.Row == current.Row) return current;
        return current with { Lower = new(current.Lower == null ? added : Insert(current.Lower.Value, added)) };
    }

    internal void RegisterKey(string key, IBinSource pack, int mappingIndex)
    {
        lock (keys) Add(keys, key, new(Array.IndexOf(packs, pack), mappingIndex));
    }

    internal void ExcludeConfig(IBinSource pack, int configIndex)
    {
        lock (keys) excluded.Add((pack, configIndex));
    }

    internal void MarkDamaged(TextureInfo info)
    {
        lock (keys) damaged.Add((info.Source, info.FrameIndex));
    }

    private Hit? Find(TextureQuery query)
    {
        if (query.IsIcon)
            return icons != null && icons.TryGetValue((query.Kind, query.Value), out var icon) ? icon : null;
        return !string.IsNullOrEmpty(query.Value) &&
            (query.IsPath ? paths : keys).TryGetValue(query.Value, out var hit) ? hit : null;
    }

    private bool Take(TextureQuery query, ref Hit? next, out TextureInfo info, bool includeDamaged = false)
    {
        while (!disposed && next is Hit hit)
        {
            next = hit.Lower?.Value;
            var pack = packs[hit.Pack];
            if (query.IsPath)
                info = new(pack, hit.Row, -1, null);
            else
            {
                var map = pack.Mappings[hit.Row];
                if ((query.Kind != null && map.Resource.Kind != query.Kind) ||
                    (excluded.Count != 0 && excluded.Contains((pack, map.Config)))) continue;
                info = new(pack, map.Image, hit.Row, query.IsIcon ? map.Resource.GameKey : query.Value);
            }
            if (includeDamaged || damaged.Count == 0 || !damaged.Contains((pack, info.FrameIndex))) return true;
        }
        info = default;
        return false;
    }

    // FM 登记地址时会遍历所有键。此处不访问原件，等到真正加载时再核对时间戳。
    internal bool TryResolve(string gameKey, out TextureInfo info) => TryGet(TextureQuery.ByKey(gameKey), out info);

    internal bool TryGet(TextureQuery query, out TextureInfo info)
    {
        lock (keys)
        {
            var hit = Find(query);
            return Take(query, ref hit, out info);
        }
    }

    internal IEnumerable<TextureInfo> Candidates(TextureQuery query, bool includeDamaged = false)
    {
        Hit? hit;
        lock (keys) hit = Find(query);
        while (hit != null)
        {
            TextureInfo info;
            lock (keys)
                if (!Take(query, ref hit, out info, includeDamaged)) yield break;
            yield return info;
        }
    }

    internal bool IsCurrent(TextureInfo info)
    {
        var image = info.Source.Images[info.ImageIndex];
        // 不同包的同名图片可能分别映射到不同资源，磁盘上的一份原图无法代表所有这些记录。
        if (image.SourceSize == 0 || paths[image.Path].Lower != null) return true;
        var file = new FileInfo(Path.Combine(Root, image.Path));
        return file.Exists
            ? file.Length == image.SourceSize && file.LastWriteTimeUtc.Ticks == image.ModifiedUtc
            : info.Source is not LegacyBin { Version: < 2 };
    }

    public void Dispose()
    {
        lock (keys)
        {
            if (disposed) return;
            disposed = true;
            foreach (var source in packs) source.Dispose();
        }
    }
}
