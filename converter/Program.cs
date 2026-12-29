using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace FMTextureOptimizer.Converter;

internal static class Program
{
    internal static bool GameRunning()
    {
        var processes = Process.GetProcessesByName("fm");
        foreach (var process in processes) process.Dispose();
        return processes.Length != 0;
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 0)
            return new Application().Run(new MainWindow());

        // 图形程序不分配额外控制台；命令行调用方通过标准输出管道接收结果。
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.Length == 2 && args[0] == "--verify")
            {
                var result = Archive.VerifyInstalled(args[1], CancellationToken.None);
                Console.WriteLine(JsonSerializer.Serialize(new { result.Count, result.Bytes }));
                return 0;
            }
            if (args.Length == 2 && args[0] == "--restore")
            {
                var result = Archive.Restore(args[1], CancellationToken.None);
                Console.WriteLine(JsonSerializer.Serialize(new { result.Count, result.Bytes, result.RetainedPack, RetainedCache = result.RetainedPack }));
                return 0;
            }
            if (args.Length < 2 || args[0] != "--convert")
                throw new ArgumentException("Usage: FMTextureOptimizer.Converter.exe --convert FOLDER [--only SUBFOLDER]... [--accept-partial] | --verify FOLDER | --restore FOLDER");
            var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool partial = false;
            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--accept-partial") partial = true;
                else if (args[i] == "--only" && i + 1 < args.Length) chosen.Add(args[++i]);
                else throw new ArgumentException("Invalid conversion option.");
            }
            var selection = Archive.Scan(args[1], CancellationToken.None).Filter(chosen.Count == 0 ? null : chosen);
            var outcome = Archive.Convert(selection, CancellationToken.None, null, _ => partial);
            // 旧脚本仍可按之前的两个属性名读取大小与未能清理的路径。
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                outcome.Destination, outcome.Converted, outcome.Preserved, outcome.SourceBytes, outcome.OutputBytes,
                outcome.Skipped, outcome.Normalized, outcome.Published, outcome.RetainedPack,
                CacheBytes = outcome.OutputBytes, RetainedCache = outcome.RetainedPack
            }));
            if (!outcome.Published) return 3;
            return outcome.Skipped.Count == 0 ? 0 : 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetBaseException().Message);
            return 1;
        }
    }
}
