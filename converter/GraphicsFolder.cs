using System.IO;
using System.Security;
using Microsoft.Win32;

namespace FMTextureOptimizer.Converter;

internal static class GraphicsFolder
{
    // Known Folder 通常已处理重定向。仅检查当前用户的固定候选位置，不搜索磁盘或读取生涯文件。
    internal static string? Detect()
    {
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var documents in DocumentsFolders())
        {
            if (string.IsNullOrWhiteSpace(documents) || !Path.IsPathFullyQualified(documents) ||
                !tried.Add(documents)) continue;
            string path = Path.Combine(documents, "Sports Interactive", "Football Manager 27", "graphics");
            if (Accessible(path)) return path;
        }
        return null;
    }

    internal static string? Alternative(string path)
    {
        path = Path.TrimEndingDirectorySeparator(path);
        string? other = null;
        if (Path.GetFileName(path).Equals("graphics", StringComparison.OrdinalIgnoreCase))
            other = Path.Combine(path, "faces");
        else if (Path.GetFileName(path).Equals("faces", StringComparison.OrdinalIgnoreCase) &&
                 Path.GetDirectoryName(path) is string parent &&
                 Path.GetFileName(parent).Equals("graphics", StringComparison.OrdinalIgnoreCase))
            other = parent;
        return other != null && Accessible(other) ? other : null;
    }

    private static bool Accessible(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            entries.MoveNext();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            return false;
        }
    }

    private static IEnumerable<string?> DocumentsFolders()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        foreach (string key in new[] { "User Shell Folders", "Shell Folders" })
        {
            string? value = null;
            try
            {
                using var folder = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\" + key);
                value = folder?.GetValue("Personal") as string;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                // 无注册表读取权限时，仍可检查下面的当前用户路径。
            }
            yield return value;
        }

        foreach (string name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            if (Environment.GetEnvironmentVariable(name) is string path)
                yield return Path.Combine(path, "Documents");
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(profile, "OneDrive", "Documents");
        yield return Path.Combine(profile, "Documents");
    }
}
