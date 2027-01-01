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
    internal int FrameIndex => Source.Images[ImageIndex].Frame;
    internal BinFrame Frame => Source.Frames[FrameIndex];
    // BC1 只存不透明图。即使没有头像标记，也不能把颜色块当作 BC3 的透明度采样。
    internal PortraitKind Portrait => Frame.IsBc1 ? PortraitKind.FullCard : Source.Images[ImageIndex].Portrait;

    public string BinPath => Source.FilePath;
    public string RelativePath => Source.Images[ImageIndex].Path;
    public string GameKey { get; }
    public string Target { get; }
    public int Width => Frame.Width;
    public int Height => Frame.Height;
    public int MipCount => Frame.MipCount;

    internal TextureInfo(IBinSource source, int image, string target, string key) =>
        (Source, ImageIndex, Target, GameKey) = (source, image, target, key);
}

// 每个扫描根只维护一套索引。大多数键只有一张图，只有重名时才分配指向旧记录的节点。
internal sealed partial class TextureCatalog : IDisposable
{
    private readonly record struct Hit(int Pack, int Row, Previous Lower = null);
    private sealed class Previous
    {
        internal readonly Hit Value;
        internal Previous(Hit value) => Value = value;
    }

    private readonly IBinSource[] packs;
    private readonly Dictionary<string, Hit> paths;
    private MappingIndex current;
    private readonly HashSet<(IBinSource Source, int Frame)> damaged = new();
    private bool disposed;

    internal string Root { get; }
    internal IReadOnlyList<IBinSource> Packs => packs;
    internal IEnumerable<string> GameKeys { get { lock (paths) return Index.Keys.Keys; } }

    // 首次扫描直接构建生效索引。提前查询时才需要先建一份纯 BIN 索引。
    private MappingIndex Index => current ??= BuildIndex(new(false), null);

    private TextureCatalog(string root, IBinSource[] sources)
    {
        Root = root;
        packs = sources;
        paths = new(packs.Sum(p => p.Images.Count), StringComparer.OrdinalIgnoreCase);
        for (int p = 0; p < packs.Length; p++)
        {
            var pack = packs[p];
            for (int i = 0; i < pack.Images.Count; i++)
                Add(paths, pack.Images[i].Path, new(p, i));
            for (int i = 0; i < pack.Configs.Count; i++)
            {
                string path = pack.Configs[i].Path;
                if (!configs.TryGetValue(path, out var file)) configs.Add(path, file = new());
                file.Sources.Add((p, i));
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
        // 建表时按包、配置和图片顺序登记，原生规则也在对应行就地解析。
        if (!index.TryAdd(key, hit)) index[key] = hit with { Lower = new(index[key]) };
    }

    internal void MarkDamaged(TextureInfo info)
    {
        lock (paths) damaged.Add((info.Source, info.FrameIndex));
    }

    private Hit? Find(TextureQuery query, MappingIndex index)
    {
        if (query.IsIcon)
            return index.Icons != null && index.Icons.TryGetValue((query.Kind, query.Value), out var icon) ? icon : null;
        return !string.IsNullOrEmpty(query.Value) &&
            (query.IsPath ? paths : index.Keys).TryGetValue(query.Value, out var hit) ? hit : null;
    }

    private bool Take(TextureQuery query, MappingIndex index, ref Hit? next, out TextureInfo info, bool includeDamaged = false)
    {
        while (!disposed && next is Hit hit)
        {
            next = hit.Lower?.Value;
            var pack = packs[hit.Pack];
            if (query.IsPath)
                info = new(pack, hit.Row, null, null);
            else
            {
                var map = hit.Row < 0 ? index.External[~hit.Row] : pack.Mappings[hit.Row];
                if (query.Kind != null && map.Resource.Kind != query.Kind) continue;
                info = new(pack, map.Image, map.Target, query.IsIcon ? map.Resource.GameKey : query.Value);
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
        lock (paths)
        {
            var index = query.IsPath ? null : Index;
            var hit = Find(query, index);
            return Take(query, index, ref hit, out info);
        }
    }

    internal IEnumerable<TextureInfo> Candidates(TextureQuery query, bool includeDamaged = false)
    {
        Hit? hit;
        MappingIndex index;
        lock (paths)
        {
            index = query.IsPath ? null : Index;
            hit = Find(query, index);
        }
        while (hit != null)
        {
            TextureInfo info;
            lock (paths)
                if (!Take(query, index, ref hit, out info, includeDamaged)) yield break;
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
        lock (paths)
        {
            if (disposed) return;
            disposed = true;
            foreach (var source in packs) source.Dispose();
        }
    }
}
