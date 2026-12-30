using System.IO;
using System.Text.Json;

namespace FMTextureOptimizer.Converter;

// 设置只随当前 Windows 用户保存。随图包复制时，BIN 不依赖此文件。
internal sealed record UiSettings(string Source = "", string Output = "", bool SelectAll = true, bool LowMemory = false)
{
    private static string FileName => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FMTextureOptimizer", "Converter.json");

    internal static UiSettings Load()
    {
        if (!File.Exists(FileName)) return new();
        var settings = JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FileName));
        if (settings?.Source == null || settings.Output == null) throw new JsonException("Invalid converter settings.");
        return settings;
    }

    internal void Save()
    {
        string path = FileName;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this));
    }
}
