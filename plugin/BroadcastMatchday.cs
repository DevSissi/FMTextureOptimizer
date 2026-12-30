using System.Collections;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace FMTextureOptimizer;

internal sealed partial class BroadcastAdapter
{
    private MatchdayCache matchday;
    private int matchdayHits;

    private void PatchMatchday(Harmony hooks, Type bridge)
    {
        // 同时段比分使用独立渲染器。只有转播插件自己启用并加载了它，才可访问它的图片缓存。
        hooks.Patch(Method(bridge, "Open"), postfix: Hook(nameof(MatchdayOpened)));
        hooks.Patch(Method(bridge, "Reset"), postfix: Hook(nameof(ReleaseMatchday)));
    }

    private static void MatchdayOpened()
    {
        // Reset 只结束比赛并归还租约，渲染器仍留在进程内。重开时沿用已接入的缓存。
        if (current.matchday != null) return;
        current.InstallGroup("matchday.images", hooks =>
        {
            var engine = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "FMTigrottoMatchday");
            var resources = engine.GetType("Matchday.Recursos", true);
            var cache = new MatchdayCache(resources);
            foreach (string method in new[] { "ArquivoEscudo", "ArquivoCompeticao", "ArquivoRosto" })
                hooks.Patch(Method(resources, method, typeof(string)), postfix: Hook(nameof(MatchdayImage)));
            current.matchday = cache;
        });
    }

    private static void MatchdayImage(MethodBase __originalMethod, string __0, ref string __result)
    {
        if (!TextureApi.IsMainThread || !uint.TryParse(__0, NumberStyles.None, CultureInfo.InvariantCulture, out uint uid) || uid == 0)
            return;
        try
        {
            string method = __originalMethod.Name;
            string key = $"fmto:{method}/{uid}";
            if (current.matchday.TryCache(key, method, uid)) __result = key;
        }
        catch (Exception error)
        {
            current.Fallback(__originalMethod.Name, error);
        }
    }

    private static void ReleaseMatchday() => current?.matchday?.Release();

    // Carregar 优先按字符串查 Imagens，命中时不接触文件。只为这场比赛借用纹理，
    // 清理时仅撤回本模块登记的键，保留渲染器的主题素材、占位图和动画。
    private sealed class MatchdayCache
    {
        private readonly IDictionary images;
        private readonly Type imageType;
        private readonly FieldInfo texture, brightness;
        private readonly Func<Texture2D, float> measure;
        private readonly Dictionary<string, TextureLease> leases = new();

        internal MatchdayCache(Type resources)
        {
            images = (IDictionary)Field(resources, "Imagens").GetValue(null);
            imageType = Method(resources, "Carregar", typeof(string)).ReturnType;
            texture = Field(imageType, "Tex");
            brightness = Field(imageType, "Brilho");
            measure = Method(resources, "BrilhoMedio", typeof(Texture2D)).CreateDelegate<Func<Texture2D, float>>();
        }

        internal bool TryCache(string key, string method, uint uid)
        {
            if (leases.TryGetValue(key, out var previous))
            {
                if (previous.Texture != null) return true;
                leases.Remove(key);
                images.Remove(key);
                previous.Dispose();
            }
            TextureQuery? query = method switch
            {
                "ArquivoEscudo" => TextureQuery.Club(uid),
                "ArquivoCompeticao" => TextureQuery.Competition(uid),
                _ => PortraitQuery(uid)
            };
            if (!query.HasValue || !TextureApi.TryBorrow(query.Value, out var lease)) return false;
            try
            {
                var image = Activator.CreateInstance(imageType);
                texture.SetValue(image, lease.Texture);
                if (method == "ArquivoEscudo") brightness.SetValue(image, measure(lease.Texture));
                current.Hit(method, uid, lease.Info, lease.Texture, ref current.matchdayHits);
                images.Add(key, image);
                leases.Add(key, lease);
                return true;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        internal void Release()
        {
            foreach (var (key, lease) in leases)
            {
                images.Remove(key);
                lease.Dispose();
            }
            leases.Clear();
        }
    }
}
