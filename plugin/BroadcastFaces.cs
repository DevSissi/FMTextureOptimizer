using System.Collections;
using System.Runtime.CompilerServices;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FMTextureOptimizer;

internal sealed partial class BroadcastAdapter
{
    private enum FaceRequest { Normal, Preview, Cutout }

    private FaceCache faces;
    private int faceHits, preloadHits, previewHits, cutoutHits;

    private void PatchFaces(Harmony hooks, Type cache)
    {
        var entry = cache.GetNestedType("Entry", BindingFlags.NonPublic) ?? throw new MissingMemberException(cache.FullName, "Entry");
        faces = new FaceCache(cache, entry);
        // GetHigh 的两个重载、GetPreview 和 GetCutout 都会经过 Get，并继续从同一个 Entry 取图。
        hooks.Patch(Method(cache, "Get", typeof(int), typeof(bool).MakeByRefType()), prefix: Hook(nameof(RequestFace)));
        hooks.Patch(Method(cache, "Peek", typeof(int)), prefix: Hook(nameof(RequestFace)));
        hooks.Patch(Method(cache, "GetPreview", typeof(int)), prefix: Hook(nameof(RequestPreview)));
        hooks.Patch(Method(cache, "GetCutout", typeof(int)), prefix: Hook(nameof(RequestCutout)));
        hooks.Patch(Method(cache, "FinishRead", entry, typeof(float)), prefix: Hook(nameof(FinishFace)));
        hooks.Patch(Method(cache, "StartRead", entry, typeof(float)), prefix: Hook(nameof(QueueFace)));
    }

    private static void RequestFace(int __0) => current.Request(__0, FaceRequest.Normal);
    private static void RequestPreview(int __0) => current.Request(__0, FaceRequest.Preview);
    private static void RequestCutout(int __0) => current.Request(__0, FaceRequest.Cutout);

    private void Request(int uid, FaceRequest stage)
    {
        if (uid <= 0 || !TextureApi.IsMainThread) return;
        try
        {
            faces.Request(uid, stage);
        }
        catch (Exception error)
        {
            Fallback("Get", error);
        }
    }

    private static bool QueueFace(object __0, ref bool __result)
    {
        if (!TextureApi.IsMainThread) return true;
        try
        {
            return current.faces.Queue(__0, ref __result);
        }
        catch (Exception error)
        {
            current.Fallback("StartRead", error);
            return true;
        }
    }

    private static bool FinishFace(object __0)
    {
        if (!TextureApi.IsMainThread || !current.faces.IsQueued(__0)) return true;
        try
        {
            current.faces.Publish(__0, preload: true);
        }
        catch (Exception error)
        {
            current.Fallback("FinishRead", error);
        }
        return false;
    }

    private static TextureQuery? PortraitQuery(long uid, bool icon = false, string personKind = null)
    {
        // 共享入口只提供数字。先找常规 UID，再尝试 r- 编号。已有正图时不能混用另一类人物的预览。
        if (personKind != "newgen")
        {
            var player = icon ? TextureQuery.PlayerIcon(uid) : TextureQuery.Player(uid);
            if (TextureApi.Exists(player)) return player;
        }
        if (personKind == "person") return null;
        var newgen = icon ? TextureQuery.NewgenIcon(uid) : TextureQuery.Newgen(uid);
        return TextureApi.Exists(newgen) ? newgen : null;
    }

    private static unsafe PortraitKind Classify(Texture2D texture, TextureInfo source)
    {
        if (source.Portrait == PortraitKind.FullCard) return source.Portrait;
        // 旧包没有分类，早期标为抠图的记录也可能带浅色边框。只在同步采样期间借用 BC3 指针。
        var top = (void*)texture.GetWritableImageData(0);
        int size = checked(source.Width * source.Height);
        if (top == null || texture.GetImageDataSize() < (nuint)size) throw new InvalidDataException("Missing BC3 portrait data.");
        return PortraitClassifier.Classify(new ReadOnlySpan<byte>(top, size), source.Width, source.Height, source.RelativePath);
    }

    // 额外状态依附于原缓存的 Entry。换名单、重建索引和清理比赛时由原缓存负责释放纹理。
    private sealed class FaceCache
    {
        private sealed class Lookup
        {
            internal readonly int Uid;
            internal readonly TextureQuery Query;
            internal readonly TextureQuery? Icon;
            internal bool Available, Loaded, PreviewChecked, HasPreview, CutoutMissing;
            internal TextureInfo Source;
            internal PortraitKind Kind;
            internal bool PreviewOnly => !Available && Icon.HasValue && !PreviewChecked;

            internal Lookup(int uid)
            {
                Uid = uid;
                var query = PortraitQuery(uid);
                Query = query.GetValueOrDefault();
                Available = query.HasValue;
                Icon = PortraitQuery(uid, icon: true, Query.Kind);
            }
        }

        private readonly ConditionalWeakTable<object, Lookup> lookups = new();
        private readonly Action ensureVersion;
        private readonly Func<int, object> register;
        private readonly Action<int, Texture2D> refresh;
        private readonly IDictionary entries;
        private readonly IList pending;
        private readonly Dictionary<Texture2D, int> owners;
        private readonly FieldInfo uid, read, texture, full, high, attempted, regularPath, regularIsCutout, cutout;
        private readonly FieldInfo preview, previewAttempted, previewPath;
        private readonly FieldInfo cached, version, dirty;
        private readonly object ready;

        internal FaceCache(Type cache, Type entry)
        {
            ensureVersion = Method(cache, "EnsureVersion").CreateDelegate<Action>();
            register = Method(cache, "Register", typeof(int)).CreateDelegate<Func<int, object>>();
            refresh = Method(cache, "RefreshPortraits", typeof(int), typeof(Texture2D)).CreateDelegate<Action<int, Texture2D>>();
            entries = (IDictionary)Field(cache, "_entries").GetValue(null);
            pending = (IList)Field(cache, "_pending").GetValue(null);
            owners = (Dictionary<Texture2D, int>)Field(cache, "_textureOwners").GetValue(null);
            cached = Field(cache, "<CachedCount>k__BackingField");
            version = Field(cache, "<Version>k__BackingField");
            dirty = Field(cache, "_reportDirty");
            uid = Field(entry, "Uid");
            read = Field(entry, "Read");
            texture = Field(entry, "Texture");
            full = Field(entry, "Full");
            high = Field(entry, "HighResolution");
            attempted = Field(entry, "Attempted");
            preview = Field(entry, "Preview");
            previewPath = Field(entry, "PreviewPath");
            previewAttempted = Field(entry, "PreviewAttempted");
            regularPath = Field(entry, "RegularPath");
            regularIsCutout = Field(entry, "RegularIsCutout");
            cutout = Field(entry, "Cutout");

            // 原 Pump 每次按比赛阶段最多处理 1 或 4 张，且设有时间预算。用已完成的
            // Task<FaceFile> 占一个队列位置，不在后台线程读取 PNG 或创建 Unity 对象。
            var file = read.FieldType.GetGenericArguments().Single();
            ready = typeof(Task).GetMethod(nameof(Task.FromResult)).MakeGenericMethod(file)
                .Invoke(null, new[] { Activator.CreateInstance(file) });
        }

        private Lookup Resolve(object entry)
        {
            if (lookups.TryGetValue(entry, out var lookup)) return lookup;
            lookup = new Lookup((int)uid.GetValue(entry));
            lookups.Add(entry, lookup);
            return lookup;
        }

        internal void Request(int id, FaceRequest stage)
        {
            ensureVersion();
            object entry = entries[id];
            if (entry == null)
            {
                var lookup = new Lookup(id);
                if (!lookup.Available && !lookup.PreviewOnly) return;
                entry = register(id);
                lookups.Add(entry, lookup);
            }
            var request = Resolve(entry);
            if (request.HasPreview && !IsAlive(entry, preview))
            {
                previewPath.SetValue(entry, null);
                previewAttempted.SetValue(entry, false);
                request.HasPreview = request.PreviewChecked = false;
            }
            if ((stage == FaceRequest.Preview || request.PreviewOnly) && !request.PreviewChecked)
                FindPreview(entry, request);
            if (!request.Available) return;
            if (request.Loaded && !IsAlive(entry, texture))
            {
                regularPath.SetValue(entry, null);
                regularIsCutout.SetValue(entry, false);
                high.SetValue(entry, false);
                full.SetValue(entry, false);
                request.Loaded = false;
            }
            if (!request.Loaded) Publish(entry, preload: false);
            // 仅缓存未找到抠图的结果。独立抠图被外部销毁后，下次请求仍需按优先级重新获取。
            if (stage == FaceRequest.Cutout && request.Loaded && request.Kind != PortraitKind.Cutout &&
                !request.CutoutMissing && !IsAlive(entry, cutout))
                FindCutout(entry, request);
        }

        // 若其他使用者提前销毁了原生对象，移除失效包装。原版按 Texture 槽计数，Preview 可与之共用。
        private bool IsAlive(object entry, FieldInfo slot)
        {
            var previous = (Texture2D)slot.GetValue(entry);
            if (previous != null) return true;
            if (previous is not null)
            {
                owners.Remove(previous);
                if (ReferenceEquals(texture.GetValue(entry), previous))
                {
                    texture.SetValue(entry, null);
                    cached.SetValue(null, (int)cached.GetValue(null) - 1);
                }
                slot.SetValue(entry, null);
            }
            return false;
        }

        internal bool IsQueued(object entry) => ReferenceEquals(read.GetValue(entry), ready);

        internal bool Queue(object entry, ref bool result)
        {
            var request = Resolve(entry);
            if (!request.Available && !request.PreviewOnly)
            {
                // RefineLookup 会重新启用磁盘预览。只有图标命中时，磁盘仍可提供正图。
                if (request.HasPreview && !(bool)previewAttempted.GetValue(entry)) previewAttempted.SetValue(entry, true);
                return true;
            }
            // RefineLookup 会重置 HighResolution。不能让随后一次磁盘查找替换已交付的 BIN 纹理。
            if (request.Loaded || read.GetValue(entry) != null) return false;
            read.SetValue(entry, ready);
            pending.Add(entry);
            result = true;
            return false;
        }

        internal void Publish(object entry, bool preload)
        {
            if (IsQueued(entry))
            {
                read.SetValue(entry, null);
                pending.Remove(entry);
            }
            var request = Resolve(entry);
            if (!request.Available)
            {
                if (request.PreviewOnly) FindPreview(entry, request);
                return;
            }
            // 失败后把这个 Entry 交还给原版的磁盘查找、重试和备用图片逻辑。
            request.Available = false;
            if (!TextureApi.TryLoadOwned(request.Query, out var image, out var source)) return;
            try
            {
                Prepare(image);
                var kind = Classify(image, source);
                cached.SetValue(null, (int)cached.GetValue(null) + 1);
                int id = request.Uid;
                owners[image] = id;
                texture.SetValue(entry, image);
                request.Loaded = true;
                request.Source = source;
                request.Kind = kind;
                request.Available = true;
                full.SetValue(entry, kind == PortraitKind.FullCard);
                regularIsCutout.SetValue(entry, kind == PortraitKind.Cutout);
                regularPath.SetValue(entry, source.RelativePath);
                high.SetValue(entry, true);
                attempted.SetValue(entry, true);
                previewAttempted.SetValue(entry, true);
                dirty.SetValue(null, true);
                version.SetValue(null, (int)version.GetValue(null) + 1);
                if (preload) current.Hit("StartRead", id, source, image, ref current.preloadHits, kind);
                else current.Hit("Get", id, source, image, ref current.faceHits, kind);
                refresh(id, image);
            }
            finally
            {
                if (!ReferenceEquals(texture.GetValue(entry), image)) Object.Destroy(image);
            }
        }

        private static bool SameFrame(TextureInfo a, TextureInfo b) => a.Source == b.Source && a.FrameIndex == b.FrameIndex;

        private void FindPreview(object entry, Lookup request)
        {
            request.PreviewChecked = true;
            if (!request.Icon.HasValue || !TextureApi.TryGet(request.Icon.Value, out var icon)) return;
            // 预览与正图共帧时由原版 Preview ?? Texture 复用同一个实例。
            if (request.Available && TextureApi.TryGet(request.Query, out var main) && SameFrame(main, icon)) return;
            if (!TextureApi.TryLoadOwned(request.Icon.Value, out var image, out var source)) return;
            try
            {
                Prepare(image);
                preview.SetValue(entry, image);
                request.HasPreview = true;
                previewPath.SetValue(entry, source.RelativePath);
                previewAttempted.SetValue(entry, true);
                owners[image] = request.Uid;
                version.SetValue(null, (int)version.GetValue(null) + 1);
                // 沿用原版只有 icon 时的同一引用。SetRoster、ClearTextures 仅销毁与 Texture 不同的
                // Preview。RegularPath 保持为空，高清请求仍可继续查找。
                if (!request.Available && (Texture2D)texture.GetValue(entry) == null)
                {
                    texture.SetValue(entry, image);
                    cached.SetValue(null, (int)cached.GetValue(null) + 1);
                    refresh(request.Uid, image);
                }
                current.Hit("GetPreview", request.Uid, source, image, ref current.previewHits);
            }
            finally
            {
                if (!ReferenceEquals(preview.GetValue(entry), image)) Object.Destroy(image);
            }
        }

        private void FindCutout(object entry, Lookup request)
        {
            foreach (var candidate in TextureApi.Candidates(request.Query))
            {
                if (SameFrame(candidate, request.Source) || candidate.Portrait == PortraitKind.FullCard ||
                    !TextureApi.TryLoadOwned(candidate, out var image)) continue;
                try
                {
                    if (Classify(image, candidate) != PortraitKind.Cutout) continue;
                    Prepare(image);
                    cutout.SetValue(entry, image);
                    current.Hit("GetCutout", request.Uid, candidate, image, ref current.cutoutHits, PortraitKind.Cutout);
                    return;
                }
                finally
                {
                    if (!ReferenceEquals(cutout.GetValue(entry), image)) Object.Destroy(image);
                }
            }
            request.CutoutMissing = true;
        }
    }
}
