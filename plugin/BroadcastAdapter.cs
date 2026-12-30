using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FMTextureOptimizer;

// 只接入已加载的 FM Scoreboards。赛前插件反射调用相同入口，无需引用或改写任一第三方 DLL。
internal sealed partial class BroadcastAdapter : IDisposable
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private static BroadcastAdapter current;
    private readonly Action<string> info, warn;
    private readonly List<Harmony> patches = new();
    private Func<string, Texture2D> fromDisk;
    private int clubHits, competitionHits, failures;

    private BroadcastAdapter(Action<string> info, Action<string> warn)
    {
        this.info = info;
        this.warn = warn;
    }

    /// <summary>等待 BepInEx 完成插件注册，卸载时先撤销适配再关闭纹理 API。</summary>
    internal static IDisposable TryInstall(Action<string> info, Action<string> warn)
    {
        var adapter = new BroadcastAdapter(info, warn);
        IL2CPPChainloader.Instance.Finished += adapter.Install;
        return adapter;
    }

    private void Install()
    {
        IL2CPPChainloader.Instance.Finished -= Install;
        if (!IL2CPPChainloader.Instance.Plugins.TryGetValue("fm.scoreboards", out var plugin) || plugin.Instance == null)
            return;
        current = this;
        var assembly = plugin.Instance.GetType().Assembly;
        InstallGroup("logos", hooks => PatchLogos(hooks, assembly.GetType("EplBroadcastState", true)));
        InstallGroup("portraits", hooks => PatchFaces(hooks, assembly.GetType("MatchPlayerFaceCache", true)));
        InstallGroup("matchday", hooks => PatchMatchday(hooks, assembly.GetType("TigrottoMatchday", true)));
    }

    private void InstallGroup(string group, Action<Harmony> install)
    {
        var hooks = new Harmony("fm27.facepacklab.broadcast." + group);
        try
        {
            install(hooks);
            patches.Add(hooks);
            info($"Broadcast adapter enabled: {group}");
        }
        catch (Exception error)
        {
            hooks.UnpatchSelf();
            warn($"Broadcast adapter unavailable: {group}. {error.GetBaseException().Message}");
        }
    }

    private static MethodInfo Method(Type type, string name, params Type[] args) =>
        type.GetMethod(name, Members, null, args, null) ?? throw new MissingMethodException(type.FullName, name);

    private static FieldInfo Field(Type type, string name) =>
        type.GetField(name, Members) ?? throw new MissingFieldException(type.FullName, name);

    private static HarmonyMethod Hook(string name) => new(typeof(BroadcastAdapter), name);

    private void PatchLogos(Harmony hooks, Type state)
    {
        fromDisk = Method(state, "LoadSharedLogoTextureFromDisk", typeof(string)).CreateDelegate<Func<string, Texture2D>>();
        var route = Hook(nameof(RouteLogo));
        hooks.Patch(Method(state, "GetOrLoadSharedClubCrest", typeof(uint), typeof(string)), transpiler: route);
        hooks.Patch(Method(state, "GetOrLoadSharedCompetitionLogo", typeof(int)), transpiler: route);
    }

    // 两个共享入口即使找不到 PNG 也会把 null 传到这里。给原来的加载点补上 UID，
    // 让原插件继续管理 LRU、配置版本、备用路径和销毁，不让其持有 FM 本体的纹理。
    private static IEnumerable<CodeInstruction> RouteLogo(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        bool club = __originalMethod.GetParameters()[0].ParameterType == typeof(uint);
        var load = club ? Method(typeof(BroadcastAdapter), nameof(LoadClub), typeof(string), typeof(uint))
                        : Method(typeof(BroadcastAdapter), nameof(LoadCompetition), typeof(string), typeof(int));
        int calls = 0;
        foreach (var code in instructions)
        {
            if (code.opcode != OpCodes.Call || !Equals(code.operand, current.fromDisk.Method))
            {
                yield return code;
                continue;
            }
            calls++;
            // 分支标签仍然指向新调用的第一条指令。
            code.opcode = OpCodes.Ldarg_0;
            code.operand = null;
            yield return code;
            yield return new CodeInstruction(OpCodes.Call, load);
        }
        if (calls != 1) throw new InvalidOperationException($"Unexpected logo loader count: {calls}.");
    }

    private static Texture2D LoadClub(string path, uint uid) =>
        current.LoadLogo(path, TextureQuery.Club(uid), uid, "GetOrLoadSharedClubCrest", ref current.clubHits);

    private static Texture2D LoadCompetition(string path, int uid) =>
        current.LoadLogo(path, TextureQuery.Competition(uid), uid, "GetOrLoadSharedCompetitionLogo", ref current.competitionHits);

    private Texture2D LoadLogo(string path, TextureQuery query, long uid, string method, ref int hits)
    {
        Texture2D texture = null;
        try
        {
            if (TextureApi.IsMainThread && TextureApi.TryLoadOwned(query, out texture, out var source))
            {
                Prepare(texture);
                Hit(method, uid, source, texture, ref hits);
                return texture;
            }
        }
        catch (Exception error)
        {
            if (texture != null) Object.Destroy(texture);
            Fallback(method, error);
        }
        return fromDisk(path);
    }

    private static void Prepare(Texture2D texture)
    {
        texture.filterMode = FilterMode.Bilinear;
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.hideFlags = HideFlags.HideAndDontSave;
    }

    private void Hit(string method, long uid, TextureInfo source, Texture2D texture, ref int hits, PortraitKind? portrait = null)
    {
        if (++hits > 5) return;
        string kind = portrait.HasValue ? $" fullCard={portrait == PortraitKind.FullCard} cutout={portrait == PortraitKind.Cutout}" : "";
        info($"Broadcast hit: {method} uid={uid} bin={Path.GetFileName(source.BinPath)} source={source.RelativePath} texture={texture.GetInstanceID()}{kind}");
    }

    private void Fallback(string method, Exception error)
    {
        if (++failures <= 4) warn($"Original broadcast fallback: {method}. {error.GetBaseException().Message}");
    }

    public void Dispose()
    {
        IL2CPPChainloader.Instance.Finished -= Install;
        foreach (var hooks in patches) hooks.UnpatchSelf();
        patches.Clear();
        ReleaseMatchday();
        current = null;
    }
}
