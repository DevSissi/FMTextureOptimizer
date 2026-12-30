using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace FMTextureOptimizer.Converter;

internal static class Program
{
    private const string Usage = """
        FMTextureOptimizer.Converter.exe
          --convert ROOT [--only FOLDER]... [--separate | --append BIN] [--accept-partial] [--low-memory]
                    [--compression performance|space]
          --migrate LEGACY_DIRECTORY [--only FOLDER]... [--exclude FOLDER]...
          --split BIN [--only FOLDER]... [--exclude FOLDER]...
          --merge LOW.bin HIGH.bin [HIGHEST.bin ...]
          --verify ROOT_OR_PACK | --restore ROOT | --inspect BIN [--list]
        Output options: --output FILE.bin | --out-dir DIR [--name NAME]...
          --preview  Calculate results without publishing.
          --replace  Allow replacement of an existing BIN, including an append target.
          --compact  Also remove superseded resources inside each input pack.
          --low-memory  Reduce parallel encoding and XML memory use during conversion.
          --compression  Encode new images with Zstd (performance, default) or Crunch (space, up to 4096x4096).
        Folders are relative to ROOT. Use . or FOLDER/. for direct images only.
        """;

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
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        try
        {
            var token = cancel.Token;
            if (args is ["--help"]) Console.WriteLine(Usage);
            else if (args is ["--verify", var path])
            {
                var result = PackManagement.Verify(path, token);
                Write(new { result.Count, result.Bytes });
            }
            else if (args is ["--restore", var root])
            {
                var result = PackManagement.Restore(root, token);
                Write(new { result.Count, result.Bytes, RetainedPack = (string?)null, RetainedCache = (string?)null });
            }
            else if (args is ["--inspect", _] or ["--inspect", _, "--list"])
                Inspect(args[1], args.Length == 3, token);
            else return Run(args, token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 4;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            var cause = JobStatus.Cause(ex);
            if (cause is OutOfMemoryException and not ImageMemoryException)
            {
                Console.Error.WriteLine("Not enough memory. Close other applications and try again.");
                if (args[0] == "--convert")
                    Console.Error.WriteLine("Try --low-memory or convert fewer folders at a time.");
            }
            else if (JobStatus.IsDiskFull(cause)) Console.Error.WriteLine("Not enough disk space.");
            else if (cause is UnauthorizedAccessException) Console.Error.WriteLine("Check file and folder permissions.");
            return 1;
        }
    }

    private static void Write<T>(T value)
    {
        using var output = Console.OpenStandardOutput();
        JsonSerializer.Serialize(output, value);
        output.WriteByte((byte)'\n');
    }

    private static void Inspect(string path, bool list, CancellationToken token)
    {
        if (!list && !Directory.Exists(path))
        {
            var (header, _) = BinFile.Inspect(path, token);
            Write(new
            {
                Count = header.Images, Bytes = header.IndexOffset + header.IndexLength,
                header.Frames, header.Configs, header.Mappings,
                Images = (object?)null, Configurations = (object?)null, Resources = (object?)null
            });
            return;
        }
        using IBinSource source = Directory.Exists(path) ? PackManagement.OpenLegacy(path, token) : BinFile.Open(path);
        Write(new
        {
            Count = source.Images.Count,
            Bytes = PackJobs.InputBytes(source),
            Frames = source.Frames.Count, Configs = source.Configs.Count, Mappings = source.Mappings.Count,
            Images = list ? source.Images.Select(item =>
            {
                token.ThrowIfCancellationRequested();
                var frame = source.Frames[item.Frame];
                return new
                {
                    item.Path, item.Frame, frame.Width, frame.Height, frame.MipCount, frame.Offset, frame.Length,
                    item.SourceSize, item.ModifiedUtc, Portrait = item.Portrait.ToString(), Codec = frame.Codec.ToString()
                };
            }) : null,
            Configurations = list ? source.Configs : null,
            Resources = list ? source.Mappings : null
        });
    }

    private static int Run(string[] args, CancellationToken token)
    {
        if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException(Usage);
        JobMode mode = args[0] switch
        {
            "--convert" => JobMode.New,
            "--merge" => JobMode.Merge,
            "--migrate" or "--split" => JobMode.Migrate,
            _ => throw new ArgumentException(Usage)
        };
        var folders = new List<string>();
        var exclude = new List<string>();
        var names = new List<string>();
        var packs = new List<string>();
        if (mode != JobMode.New) packs.Add(args[1]);
        bool preview = false, replace = false, compact = false, partial = false, lowMemory = false;
        CompressionMode? compression = null;
        string? directory = null, output = null;
        for (int i = 2; i < args.Length; i++)
        {
            string arg = args[i];
            string Value()
            {
                if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(args[i]))
                    throw new ArgumentException($"Missing value for {arg}.");
                return args[i];
            }

            switch (arg)
            {
                case "--only" when mode != JobMode.Merge: folders.Add(Value()); break;
                case "--exclude" when mode == JobMode.Migrate: exclude.Add(Value()); break;
                case "--separate" when mode == JobMode.New: mode = JobMode.Separate; break;
                case "--append" when mode == JobMode.New: mode = JobMode.Append; packs.Add(Value()); break;
                case "--output" when output == null: output = Path.GetFullPath(Value()); break;
                case "--out-dir" when directory == null: directory = Path.GetFullPath(Value()); break;
                case "--name": names.Add(Value()); break;
                case "--preview": preview = true; break;
                case "--replace": replace = true; break;
                case "--compact": compact = true; break;
                case "--accept-partial" when args[0] == "--convert": partial = true; break;
                case "--low-memory" when args[0] == "--convert": lowMemory = true; break;
                case "--compression" when args[0] == "--convert" && compression == null:
                    compression = Value() switch
                    {
                        "performance" => CompressionMode.Performance,
                        "space" => CompressionMode.Space,
                        _ => throw new ArgumentException("Use --compression performance or --compression space.")
                    };
                    break;
                default:
                    if (mode == JobMode.Merge && !arg.StartsWith("--", StringComparison.Ordinal)) packs.Add(arg);
                    else throw new ArgumentException($"Invalid option: {arg}");
                    break;
            }
        }
        if (args[0] == "--split" && (Directory.Exists(args[1]) || folders.Count + exclude.Count == 0))
            throw new ArgumentException("Specify one BIN and at least one --only or --exclude folder.");
        if (args[0] == "--migrate" && !Directory.Exists(args[1]))
            throw new ArgumentException("Specify the 1.x directory containing index.tsv.");
        if (mode != JobMode.Separate && names.Count > 1 ||
            output != null && (mode == JobMode.Separate || names.Count > 0 || directory != null))
            throw new ArgumentException("Use --output FILE or --out-dir DIR with optional --name values.");
        var source = args[0] == "--convert" ? Archive.Scan(args[1], token) : null;
        directory ??= output != null ? Path.GetDirectoryName(output)! : mode switch
        {
            JobMode.New or JobMode.Separate => PackLayout.Current.At(source!.Root),
            JobMode.Migrate when args[0] == "--migrate" => args[1],
            _ => Path.GetDirectoryName(Path.GetFullPath(packs[0]))!
        };
        string? name = output != null ? Path.GetFileName(output) :
            mode == JobMode.Separate ? null : names.FirstOrDefault();
        var request = new JobRequest(mode, directory, name, source, folders.Count > 0 ? [.. folders] : null,
            [.. packs], mode == JobMode.Separate && names.Count > 0 ? [.. names] : null, compact,
            exclude.Count > 0 ? [.. exclude] : null, lowMemory, compression ?? CompressionMode.Performance);
        var plan = PackJobs.Plan(request);
        var leftovers = JobStatus.FindLeftovers(Path.GetFullPath(directory));
        if (leftovers.Length > 0)
        {
            Console.Error.WriteLine("Possible temporary files or backups. Keep them until other jobs and saved packs are checked.");
            foreach (string path in leftovers) Console.Error.WriteLine(path);
        }
        bool replacing = plan.Outputs.Any(item => item.Replaces);
        if (!preview && replacing && !replace)
            throw new IOException("Output already exists. Preview the plan and pass --replace to confirm.");

        var status = plan.Status;
        try { return Execute(plan, directory, preview, !replacing || partial, token); }
        catch
        {
            if (status.Progress is { } step)
                Console.Error.WriteLine($"{step.Phase}, processed {step.Current}: {step.Path}");
            if (status.UncertainOutputs.Count != 0)
            {
                Console.Error.WriteLine("Could not confirm all replacements. Check these outputs and their backups:");
                foreach (string path in status.UncertainOutputs) Console.Error.WriteLine(path);
            }
            else Console.Error.WriteLine(status.Published ? "Packs were saved before the error." :
                status.RolledBack ? "Publication rolled back. Previous packs restored." :
                "Not published. No existing packs were replaced.");
            throw;
        }
        finally
        {
            foreach (string path in status.RetainedFiles)
                Console.Error.WriteLine($"Check retained temporary file or backup: {path}");
        }
    }

    private static int Execute(JobPlan plan, string directory, bool preview, bool allowSkipped, CancellationToken token)
    {
        using var batch = PackJobs.Prepare(plan, token);
        var results = batch.Results;
        var skipped = results.SelectMany(item => item.Skipped).ToList();
        bool publish = !preview && results.Any(item => item.OutputBytes > 0) &&
            (allowSkipped || skipped.Count == 0);
        if (publish) batch.Publish(token);
        long bytes = results.Sum(item => item.OutputBytes);
        string? retained = batch.RetainedPacks.FirstOrDefault();
        // 保留 1.x 脚本使用的汇总字段，分包明细以及有序输入另列。
        Write(new
        {
            Destination = results.Length == 1 ? results[0].Destination : Path.GetFullPath(directory),
            Converted = results.Sum(item => item.Converted), Preserved = results.Sum(item => item.Preserved),
            SourceBytes = results.Sum(item => item.SourceBytes), OutputBytes = bytes,
            Skipped = skipped, Normalized = results.SelectMany(item => item.Normalized),
            plan.Status.Published, RetainedPack = retained, CacheBytes = bytes, RetainedCache = retained,
            batch.RetainedPacks, Results = results,
            Outputs = plan.Outputs.Select(item => new { item.Destination, item.Folders, item.Packs, item.Replaces }),
            plan.Exclude
        });
        if (preview) return 0;
        return !publish ? 3 : skipped.Count > 0 ? 2 : 0;
    }
}
