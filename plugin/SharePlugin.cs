using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SI.Core;
using UnityEngine;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;

namespace FMTextureOptimizer;

[BepInPlugin(Id, "FM Texture Optimizer", "2.1.1")]
public sealed class SharePlugin : BasePlugin
{
    private const string Id = "fm27.facepacklab";
    private static SharePlugin instance;
    private readonly Harmony hooks = new(Id);
    private IDisposable broadcast;
    private long hits, failures;
    private int mapped, scanErrors;

    public override void Load()
    {
        try
        {
            var assembly = typeof(SharePlugin).Assembly;
            var library = Path.Combine(Path.GetDirectoryName(assembly.Location)!, "native", "libzstd.dll");
            if (!File.Exists(library)) throw new FileNotFoundException("Missing native/libzstd.dll.");
            NativeLibrary.SetDllImportResolver(assembly, Resolve);
            // 旧包只依赖 Zstd。首次读取 Crunch 帧时再加载转码库。
            _ = ZstdVersion();
            TextureApi.Initialize(Environment.CurrentManagedThreadId, Log.LogInfo, Log.LogWarning);
            instance = this;
            hooks.Patch(AccessTools.Method(typeof(LocalTextureResourceProvider), nameof(LocalTextureResourceProvider.Provide)),
                prefix: new HarmonyMethod(typeof(SharePlugin), nameof(Supply)),
                finalizer: new HarmonyMethod(typeof(SharePlugin), nameof(RestorePath)));
            Log.LogInfo("Ready. BC1/BC3 texture lookup enabled.");
            try
            {
                hooks.Patch(AccessTools.Method(typeof(EnumerateLocalAssetsOp), nameof(EnumerateLocalAssetsOp.LocateConfigs)),
                    postfix: new HarmonyMethod(typeof(SharePlugin), nameof(RegisterArchived)));
                hooks.Patch(AccessTools.Method(typeof(EnumerateLocalAssetsOp), nameof(EnumerateLocalAssetsOp.ParseConfigFolder)),
                    prefix: new HarmonyMethod(typeof(SharePlugin), nameof(Scan)));
                Log.LogInfo("Optimized configuration lookup enabled.");
            }
            catch (Exception error)
            {
                Log.LogWarning($"Original configuration scanner retained: {error.Message}");
            }
            try { broadcast = BroadcastAdapter.TryInstall(Log.LogInfo, Log.LogWarning); }
            catch (Exception error) { Log.LogWarning($"Broadcast adapter unavailable: {error.Message}"); }
        }
        catch (Exception error)
        {
            Disable();
            Log.LogWarning($"Original FM loader retained: {error.Message}");
        }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? options)
    {
        if (name is not ("libzstd.dll" or "fmtocrunch.dll")) return IntPtr.Zero;
        return NativeLibrary.Load(Path.Combine(Path.GetDirectoryName(assembly.Location)!, "native", name));
    }

    [DllImport("libzstd.dll", EntryPoint = "ZSTD_versionNumber", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ZstdVersion();

    private static string Folder(EnumerateLocalAssetsOp scan, string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(scan.m_baseFolder, path ?? "")));

    private static bool Scan(EnumerateLocalAssetsOp __instance, string __0)
    {
        var plugin = instance;
        if (plugin == null) return true;
        try
        {
            string folder = Folder(__instance, __0);
            if (!ConfigLoader.CanSkip(__instance.m_baseFolder, folder)) return true;
            if (Interlocked.Increment(ref plugin.mapped) <= 5)
                plugin.Log.LogInfo($"Configuration hit: {folder}");
            return false;
        }
        catch (Exception error)
        {
            if (Interlocked.Increment(ref plugin.scanErrors) <= 3)
                plugin.Log.LogWarning($"Original configuration fallback: {__0}. {error.Message}");
            return true;
        }
    }

    // 等到根目录的子目录都已扫描，再统一登记所有 BIN。子目录和 XML 可以只剩一部分，也可以完全不存在。
    private static void RegisterArchived(EnumerateLocalAssetsOp __instance, string __0)
    {
        var plugin = instance;
        if (plugin == null) return;
        try
        {
            string folder = Folder(__instance, __0);
            int count = ConfigLoader.Apply(__instance, folder);
            if (count > 0) plugin.Log.LogInfo($"Standalone mappings: {folder} keys={count}");
        }
        catch (Exception error)
        {
            if (Interlocked.Increment(ref plugin.scanErrors) <= 3)
                plugin.Log.LogWarning($"Standalone registration failed: {__0}. {error.Message}");
        }
    }

    private readonly record struct NativePath(ResourceLocationBase Location, string Alias);

    private static bool Supply(ProvideHandle __0, out NativePath __state)
    {
        __state = default;
        var plugin = instance;
        if (plugin == null) return true;
        Texture2D texture;
        TextureInfo info;
        string source = null;
        try
        {
            source = __0.Location.InternalId;
            if (!TextureDirectoryIndex.TryLoad(source, out texture, out info, out var original))
            {
                // 同一键的原始 PNG/JPG 可能只存在于低优先级包。原生提供器同步读取，返回后还原共享地址。
                if (original != null && __0.Location.TryCast<ResourceLocationBase>() is { } location)
                {
                    __state = new(location, source);
                    location.m_Id = original;
                }
                return true;
            }
        }
        catch (Exception error)
        {
            if (Interlocked.Increment(ref plugin.failures) <= 3)
                plugin.Log.LogWarning($"Original texture fallback: {source}. {error.Message}");
            return true;
        }
        // 每个请求取得独立纹理。Complete 后由 FM 的 Release 销毁，不加入插件缓存，也不能二次提交。
        __0.Complete(texture, true, null);
        if (++plugin.hits <= 3)
            plugin.Log.LogInfo($"Game hit {plugin.hits}: {info.BinPath} -> {info.RelativePath} ({info.Frame.Codec})");
        return false;
    }

    private static void RestorePath(NativePath __state)
    {
        if (__state.Location != null) __state.Location.m_Id = __state.Alias;
    }

    private void Disable()
    {
        instance = null;
        try { broadcast?.Dispose(); }
        catch (Exception error) { Log.LogWarning($"Broadcast adapter cleanup failed: {error.Message}"); }
        broadcast = null;
        try { hooks.UnpatchSelf(); }
        finally { TextureApi.Shutdown(); }
    }

    public override bool Unload()
    {
        Disable();
        Log.LogInfo($"Stopped. hits={hits} failures={failures} configs={mapped} scanErrors={scanErrors}");
        return true;
    }
}
