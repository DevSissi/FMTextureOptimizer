using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using SI.Core;
using UnityEngine;
using UnityEngine.ResourceManagement.ResourceProviders;
using Object = UnityEngine.Object;

namespace FMTextureOptimizer;

// 保留 FM 的目录发现顺序和资源生命周期，按组复用完整的映射，按需读取纹理。
[BepInPlugin(Id, "FM Texture Optimizer", "1.3.0")]
public sealed class SharePlugin : BasePlugin
{
    private const string Id = "fm27.facepacklab";
    private static SharePlugin instance;
    private readonly Harmony hooks = new(Id);
    private TextureDirectoryIndex directories;
    private int gameThread;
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
            // 首次启用先确认随包的库可以解码，避免玩家打开头像时才发现缺少依赖。
            _ = ZstdVersion();
            gameThread = Environment.CurrentManagedThreadId;
            directories = new TextureDirectoryIndex(Log.LogInfo, Log.LogWarning);
            instance = this;
            hooks.Patch(AccessTools.Method(typeof(LocalTextureResourceProvider), nameof(LocalTextureResourceProvider.Provide)),
                prefix: new HarmonyMethod(typeof(SharePlugin), nameof(Supply)));
            Log.LogInfo("Ready. BC3 + Zstd texture lookup enabled.");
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
        }
        catch (Exception error)
        {
            Disable();
            Log.LogWarning($"Original FM loader retained: {error.Message}");
        }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? options)
    {
        if (name != "libzstd.dll") return IntPtr.Zero;
        return NativeLibrary.Load(Path.Combine(Path.GetDirectoryName(assembly.Location)!, "native", name));
    }

    [DllImport("libzstd.dll", EntryPoint = "ZSTD_versionNumber", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ZstdVersion();

    private static bool Scan(EnumerateLocalAssetsOp __instance, string __0)
    {
        var plugin = instance;
        if (plugin == null) return true;
        try
        {
            string root = __instance.m_baseFolder;
            string folder = Path.GetFullPath(Path.Combine(root, __0 ?? ""));
            if (!plugin.directories.TryConfig(root, folder, out bool defer, out var config)) return true;
            if (defer) return false;
            if (!ConfigLoader.Apply(__instance, Path.Combine(folder, "config.xml"), config)) return true;
            if (Interlocked.Increment(ref plugin.mapped) <= 5)
                plugin.Log.LogInfo($"Configuration hit: {folder} records={config.Rows.Count}");
            return false;
        }
        catch (Exception error)
        {
            if (Interlocked.Increment(ref plugin.scanErrors) <= 3)
                plugin.Log.LogWarning($"Original configuration fallback: {__0}. {error.Message}");
            return true;
        }
    }

    // 删除源文件夹后游戏不会再调用该目录的 ParseConfigFolder。扫描纹理包所在目录时补齐这些映射。
    private static void RegisterArchived(EnumerateLocalAssetsOp __instance, string __0)
    {
        var plugin = instance;
        if (plugin == null) return;
        try
        {
            string folder = Path.GetFullPath(Path.Combine(__instance.m_baseFolder, __0 ?? ""));
            int groups = 0, rows = 0;
            foreach (var (path, config) in plugin.directories.DeferredConfigs(__instance.m_baseFolder, folder))
            {
                var relative = Path.GetRelativePath(__instance.m_baseFolder, Path.GetDirectoryName(path));
                if (relative != "." && __instance.IsExcluded(relative)) continue;
                if (!ConfigLoader.Apply(__instance, path, config)) continue;
                rows += config.Rows.Count;
                groups++;
            }
            if (groups > 0)
                plugin.Log.LogInfo($"Standalone mappings: {folder} configs={groups} rows={rows}");
        }
        catch (Exception error)
        {
            if (Interlocked.Increment(ref plugin.scanErrors) <= 3)
                plugin.Log.LogWarning($"Standalone registration failed: {__0}. {error.Message}");
        }
    }

    private static bool Supply(ProvideHandle __0)
    {
        var plugin = instance;
        if (plugin == null || Environment.CurrentManagedThreadId != plugin.gameThread) return true;
        Texture2D texture = null;
        string source = null;
        try
        {
            source = __0.Location.InternalId;
            if (!plugin.directories.Locate(source, out var pack, out var image)) return true;
            texture = Bc3Texture.Read(pack, image, out _);
            source = image.Source;
            texture.name = Path.GetFileNameWithoutExtension(source);
        }
        catch (Exception error)
        {
            if (texture != null) Object.Destroy(texture);
            if (++plugin.failures <= 3)
                plugin.Log.LogWarning($"Original texture fallback: {source}. {error.Message}");
            return true;
        }
        // Complete 后纹理已交给 FM，不能再提交一次原生请求。
        __0.Complete(texture, true, null);
        if (++plugin.hits <= 3) plugin.Log.LogInfo($"Game hit {plugin.hits}: {source} (bc3zstd)");
        return false;
    }

    private void Disable()
    {
        instance = null;
        try { hooks.UnpatchSelf(); }
        finally { directories?.Dispose(); }
    }

    public override bool Unload()
    {
        Disable();
        Log.LogInfo($"Stopped. hits={hits} failures={failures} configs={mapped} scanErrors={scanErrors}");
        return true;
    }
}
