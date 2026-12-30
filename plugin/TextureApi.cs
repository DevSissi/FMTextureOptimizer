using UnityEngine;
using Object = UnityEngine.Object;

namespace FMTextureOptimizer;

/// <summary>只读借用的纹理。使用期间保留租约，结束后在 Unity 主线程 Dispose，不能自行销毁纹理。</summary>
public sealed class TextureLease : IDisposable
{
    public Texture2D Texture { get; private set; }
    public TextureInfo Info { get; }

    internal TextureLease(Texture2D texture, TextureInfo info) => (Texture, Info) = (texture, info);

    /// <summary>最后一份租约归还时销毁纹理。重复归还不产生额外操作。</summary>
    public void Dispose()
    {
        if (Texture is null) return;
        TextureApi.Release(Info, Texture);
        Texture = null;
    }
}

/// <summary>
/// 统一访问 FM 扫描到的图包。索引查询可在后台使用，涉及 Unity 对象的 Try 方法在非主线程返回 false。
/// 加载失败时继续尝试低优先级包，全部失败时由调用方执行原有的回退逻辑。
/// </summary>
public static class TextureApi
{
    private sealed class Shared
    {
        internal readonly Texture2D Texture;
        internal int References = 1;
        internal Shared(Texture2D texture) => Texture = texture;
    }

    private static readonly Dictionary<string, TextureCatalog> directories = new(StringComparer.OrdinalIgnoreCase);
    private static volatile TextureCatalog[] catalogs = Array.Empty<TextureCatalog>();
    private static volatile int mainThread;
    private static Action<string> logInfo, logWarning;
    private static int failures;

    // 只有主动借用者之间共享对象。FM 与转播插件会自行 Destroy，不能把同一份纹理转交给两个所有者。
    private static readonly Dictionary<(IBinSource Source, int Image), Shared> borrowed = new();
    private static readonly Dictionary<int, (IntPtr Pointer, TextureInfo Info)> sources = new();
    private static readonly Queue<int> tracked = new();

    public static bool IsMainThread => Environment.CurrentManagedThreadId == mainThread;

    internal static void Initialize(int gameThread, Action<string> info, Action<string> warn)
    {
        logInfo = info;
        logWarning = warn;
        failures = 0;
        mainThread = gameThread;
    }

    // 最近的图包目录限定扫描范围，损坏或缺图时不能越过它去取上一级目录中的旧副本。
    internal static TextureCatalog Discover(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        lock (directories)
        {
            if (mainThread == 0) return null;
            if (directories.TryGetValue(root, out var catalog)) return catalog;
            var visited = new List<string>();
            for (string current = root; current != null; current = Path.GetDirectoryName(current))
            {
                if (directories.TryGetValue(current, out catalog)) break;
                visited.Add(current);
                string folder = TextureArchive.SelectFolder(current);
                if (!Directory.Exists(folder) && !File.Exists(folder)) continue;
                try
                {
                    catalog = TextureCatalog.Open(current, logInfo, logWarning);
                    // 无根目录参数的查询优先使用更具体的子目录，顺序与 FM 扫描线程的完成先后无关。
                    if (catalog != null)
                        catalogs = catalogs.Append(catalog)
                            .OrderByDescending(c => c.Root.Count(ch => ch == Path.DirectorySeparatorChar))
                            .ThenBy(c => c.Root, StringComparer.Ordinal).ToArray();
                }
                catch (Exception error)
                {
                    logWarning($"Pack unavailable: {folder}. {error.Message}");
                }
                break;
            }
            foreach (string directory in visited) directories.Add(directory, catalog);
            return catalog;
        }
    }

    /// <summary>查询索引是否含有候选记录，不读取原件或压缩帧。</summary>
    public static bool Exists(TextureQuery query) => TryGet(query, out _);

    /// <summary>获取当前优先级最高的记录。尚未按需读取的帧可能在加载时发现损坏。</summary>
    public static bool TryGet(TextureQuery query, out TextureInfo info)
    {
        foreach (var catalog in catalogs)
            if (catalog.TryGet(query, out info)) return true;
        info = default;
        return false;
    }

    /// <summary>从高到低枚举可用的索引记录，供需要额外筛选图片类型的调用方使用。</summary>
    public static IEnumerable<TextureInfo> Candidates(TextureQuery query)
    {
        foreach (var catalog in catalogs)
            foreach (var candidate in catalog.Candidates(query))
                yield return candidate;
    }

    /// <summary>创建独立纹理，所有权转移给调用方。调用方或接收纹理的游戏系统负责销毁。</summary>
    public static bool TryLoadOwned(TextureQuery query, out Texture2D texture, out TextureInfo info) =>
        TryAcquire(query, null, false, out texture, out info);

    internal static bool TryLoadOwned(this TextureCatalog catalog, TextureQuery query, out Texture2D texture, out TextureInfo info) =>
        TryAcquire(query, catalog, false, out texture, out info);

    /// <summary>只加载指定候选并转移所有权，失败时不自动改用其他图片。</summary>
    public static bool TryLoadOwned(TextureInfo candidate, out Texture2D texture)
    {
        if (IsMainThread)
            foreach (var catalog in catalogs)
                if (catalog.Packs.Contains(candidate.Source)) return TryCreate(catalog, candidate, out texture);
        texture = null;
        return false;
    }

    /// <summary>借用共享纹理。使用完毕后在主线程归还租约，调用方不得修改或销毁共享对象。</summary>
    public static bool TryBorrow(TextureQuery query, out TextureLease lease)
    {
        lease = null;
        if (!TryAcquire(query, null, true, out var texture, out var info)) return false;
        lease = new(texture, info);
        return true;
    }

    private static bool TryAcquire(TextureQuery query, TextureCatalog scope, bool share, out Texture2D texture, out TextureInfo info)
    {
        texture = null;
        info = default;
        if (!IsMainThread) return false;
        var active = catalogs;
        for (int i = 0; i < (scope == null ? active.Length : 1); i++)
        {
            var catalog = scope ?? active[i];
            foreach (var candidate in catalog.Candidates(query))
            {
                var key = (candidate.Source, candidate.ImageIndex);
                if (share && borrowed.TryGetValue(key, out var item) && item.Texture != null)
                {
                    item.References++;
                    texture = item.Texture;
                }
                else
                {
                    if (!TryCreate(catalog, candidate, out texture)) continue;
                    if (share) borrowed[key] = new(texture);
                }
                info = candidate;
                return true;
            }
        }
        return false;
    }

    private static bool TryCreate(TextureCatalog catalog, TextureInfo info, out Texture2D texture)
    {
        texture = null;
        try
        {
            if (!catalog.IsCurrent(info)) return false;
            texture = Bc3Texture.Read(info.Source, info.FrameIndex, out _);
            texture.name = Path.GetFileNameWithoutExtension(info.RelativePath);
            Track(texture, info);
            return true;
        }
        catch (Exception error)
        {
            if (texture != null) Object.Destroy(texture);
            texture = null;
            if (error is InvalidDataException or EndOfStreamException) catalog.MarkDamaged(info);
            if (++failures <= 5)
                logWarning($"Texture candidate failed: {info.BinPath} [{info.RelativePath}]. {error.Message}");
            return false;
        }
    }

    // IL2CPP 可能为同一原生对象重新创建托管包装。只记录实例 ID 和指针，不持有转交出去的 Texture2D。
    // 每次加载有限量地回收已销毁对象的记录，避免遍历全部纹理或在比赛期间逐帧轮询。
    private static void Track(Texture2D texture, TextureInfo info)
    {
        for (int i = 0; i < 2 && tracked.Count >= 64; i++)
        {
            int old = tracked.Dequeue();
            if (Object.DoesObjectWithInstanceIDExist(old)) tracked.Enqueue(old);
            else sources.Remove(old);
        }
        int id = texture.GetInstanceID();
        if (!sources.ContainsKey(id)) tracked.Enqueue(id);
        sources[id] = (texture.Pointer, info);
    }

    /// <summary>查询存活纹理的实际来源，失败时返回 false。调用不会延长纹理生命周期。</summary>
    public static bool TryGetSource(Texture2D texture, out TextureInfo info)
    {
        info = default;
        if (!IsMainThread || texture == null ||
            !sources.TryGetValue(texture.GetInstanceID(), out var record) || record.Pointer != texture.Pointer) return false;
        info = record.Info;
        return true;
    }

    internal static void Release(TextureInfo info, Texture2D texture)
    {
        if (mainThread == 0) return;
        if (!IsMainThread) throw new InvalidOperationException("Return texture leases on the Unity main thread.");
        var key = (info.Source, info.ImageIndex);
        // 外部误销毁后可能已为同一图片创建了新对象。旧租约不能减少新对象的引用计数。
        if (!borrowed.TryGetValue(key, out var item) || !ReferenceEquals(item.Texture, texture)) return;
        if (--item.References > 0) return;
        borrowed.Remove(key);
        if (texture != null) Object.Destroy(texture);
    }

    internal static void Shutdown()
    {
        lock (directories)
        {
            if (borrowed.Count != 0 && !IsMainThread)
                throw new InvalidOperationException("Release borrowed textures on the Unity main thread.");
            mainThread = 0;
            foreach (var item in borrowed.Values)
                if (item.Texture != null) Object.Destroy(item.Texture);
            borrowed.Clear();
            tracked.Clear();
            sources.Clear();
            foreach (var catalog in catalogs) catalog.Dispose();
            catalogs = Array.Empty<TextureCatalog>();
            directories.Clear();
            logInfo = logWarning = null;
        }
    }
}
