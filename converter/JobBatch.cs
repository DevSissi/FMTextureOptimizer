using System.Diagnostics;
using System.IO;

namespace FMTextureOptimizer.Converter;

/// <summary>
/// 一批输出共享确认和提交边界。合并计划借用打开的输入包，取消或不发布时直接释放此对象。
/// 所有成品通过回读校验后才修改目标文件。
/// </summary>
internal sealed class JobBatch : IDisposable
{
    private sealed record Pending(JobOutput Output, string Staging, MergePlan? Merge, JobResult Result)
    {
        internal string Backup => Staging + ".old";
    }

    private readonly List<Pending> pending = [];
    private readonly List<IBinSource> sources = [];
    private readonly List<string> temporary = [];
    private string? createdDirectory;
    private bool finished;

    internal JobResult[] Results { get; private set; } = [];
    internal List<string> RetainedPacks { get; } = [];

    internal void Prepare(JobPlan plan, CancellationToken token, IProgress<JobProgress>? progress)
    {
        var results = new List<JobResult>();
        foreach (var output in plan.Outputs)
        {
            token.ThrowIfCancellationRequested();
            output.CheckDestination();
            if (output.Replaces && !output.Packs.Contains(output.Destination, StringComparer.OrdinalIgnoreCase))
                CheckOriginals(output, token, progress);
            results.Add(PrepareOutput(plan, output, token, progress));
        }
        Results = results.ToArray();
    }

    private static void CheckOriginals(JobOutput output, CancellationToken token, IProgress<JobProgress>? progress)
    {
        using var previous = BinFile.OpenForOriginals(output.Destination, token);
        string directory = Path.GetDirectoryName(output.Destination)!;
        string root = output.Source?.Root ?? Path.GetDirectoryName(directory) ?? directory;
        try
        {
            PackManagement.RequireOriginals(root, previous, token, progress, requireMatch: false,
                roots: output.Source?.Roots);
        }
        catch (MissingOriginalException error)
        {
            throw new JobReplacementException(output.Destination, error);
        }
    }

    private static string TemporaryFile(string directory) => Path.Combine(directory, $".fmto-{Guid.NewGuid():N}.tmp");

    private void BeginWrite(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            createdDirectory = directory;
        }
        temporary.Add(path);
    }

    private IBinSource Open(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IBinSource source = Directory.Exists(path) ? PackManagement.OpenLegacy(path, token) : BinFile.Open(path);
        sources.Add(source);
        return source;
    }

    private JobResult PrepareOutput(JobPlan plan, JobOutput output, CancellationToken token,
        IProgress<JobProgress>? progress)
    {
        string directory = Path.GetDirectoryName(output.Destination)!;
        var inputs = new List<IBinSource>();
        long sourceBytes = output.SourceBytes;
        foreach (string pack in output.Packs)
        {
            progress?.Report(new(Phase.PriorPack, inputs.Count, output.Packs.Length, pack));
            var input = Open(pack, token);
            sourceBytes += PackJobs.InputBytes(input);
            if (plan.Mode == JobMode.Migrate && (output.Folders.Length > 0 || plan.Exclude.Length > 0))
                input = new JobSlice(input, output.Folders, plan.Exclude, token);
            inputs.Add(input);
        }
        bool compact = plan.Compact || (plan.Mode is JobMode.New or JobMode.Append && output.Folders.Length > 1);
        string staging = TemporaryFile(directory);
        var encoded = new EncodeResult(0, [], []);
        if (output.Source is { } selection)
        {
            BeginWrite(staging);
            encoded = Archive.Encode(selection, () => new BinWriter(staging), token, progress);
            if (encoded.Converted == 0)
                return new(output.Destination, 0, 0, sourceBytes, 0, encoded.Skipped, encoded.Normalized, null);
            if (inputs.Count != 0 || compact) inputs.Add(Open(staging, token));
        }

        MergePlan? merge = null;
        MergeStats? stats = null;
        if (inputs.Count > 0)
        {
            progress?.Report(new(Phase.Merging, 0, 0, output.Destination));
            merge = MergeEngine.Plan(inputs, compact, token);
            // 只有任务层知道单个输入是刚编码的新图，还是需要原样迁移的旧包。
            stats = plan.Mode switch
            {
                JobMode.New or JobMode.Separate => merge.Stats with { Added = merge.Images.Count, Retained = 0 },
                JobMode.Migrate => merge.Stats with { Added = 0, Retained = merge.Images.Count },
                _ => merge.Stats
            };
            // 编码器已按原件内容共享帧。合并计划没有精简任何表时，复用刚写好的临时包。
            if (output.Source != null && inputs.Count == 1 && inputs[0].Images.Count == merge.Images.Count &&
                inputs[0].Frames.Count == merge.Stats.Frames && inputs[0].Mappings.Count == merge.Mappings.Count &&
                inputs[0].Configs.Count == merge.Configs.Count)
                merge = null;
            else if (output.Source != null) staging = TemporaryFile(directory);
        }

        long bytes = merge?.Stats.EstimatedBytes ?? new FileInfo(staging).Length;
        int preserved = output.Source == null ? merge!.Images.Count : stats?.Retained ?? 0;
        var result = new JobResult(output.Destination, encoded.Converted, preserved, sourceBytes,
            bytes, encoded.Skipped, encoded.Normalized, stats);
        pending.Add(new(output, staging, merge, result));
        return result;
    }

    /// <summary>在用户确认合并统计及替换范围后调用。取消、校验失败或写入失败时保留原有文件。</summary>
    internal void Publish(CancellationToken token, IProgress<JobProgress>? progress = null)
    {
        if (finished) throw new InvalidOperationException("This batch is already closed.");
        finished = true;
        if (pending.Count == 0) throw new InvalidOperationException("No textures were converted.");
        foreach (var item in pending)
        {
            token.ThrowIfCancellationRequested();
            item.Output.CheckDestination();
            if (item.Merge != null)
            {
                BeginWrite(item.Staging);
                var clock = Stopwatch.StartNew();
                item.Merge.Write(item.Staging, token, (current, total) =>
                {
                    if (current != total && clock.ElapsedMilliseconds < 120) return;
                    progress?.Report(new(Phase.Merging, current, total, item.Output.Destination));
                    clock.Restart();
                });
            }
            var verified = PackManagement.VerifyStaged(item.Staging, token, progress, item.Output.Destination);
            if (verified.Bytes != item.Result.OutputBytes ||
                verified.Count != (item.Result.Stats?.Images ?? item.Result.Converted))
                throw new InvalidDataException($"Output does not match the plan: {item.Output.Destination}");
        }
        CloseSources();
        Commit(token, progress);
    }

    private void Commit(CancellationToken token, IProgress<JobProgress>? progress)
    {
        int committed = 0;
        try
        {
            foreach (var item in pending)
            {
                string destination = item.Output.Destination;
                progress?.Report(new(Phase.Publishing, committed, pending.Count, destination));
                token.ThrowIfCancellationRequested();
                item.Output.CheckDestination();
                if (item.Output.Replaces) File.Replace(item.Staging, destination, item.Backup);
                else File.Move(item.Staging, destination);
                committed++;
            }
        }
        catch (Exception error)
        {
            var failures = new List<Exception>();
            while (committed > 0)
            {
                var item = pending[--committed];
                try
                {
                    if (item.Output.Replaces) File.Replace(item.Backup, item.Output.Destination, null);
                    else File.Move(item.Output.Destination, item.Staging);
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    // 不清理未能复位的备份，继续回滚同批的其他文件。
                    string path = item.Output.Replaces ? item.Backup : item.Output.Destination;
                    failures.Add(new IOException($"Rollback failed. Retained file: {path}", rollback));
                }
            }
            if (failures.Count > 0) throw new AggregateException("Could not roll back all outputs.", [error, .. failures]);
            throw;
        }
        foreach (var item in pending)
        {
            if (!item.Output.Replaces) continue;
            try { File.Delete(item.Backup); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                RetainedPacks.Add(item.Backup);
            }
        }
    }

    private void CloseSources()
    {
        foreach (var source in sources) source.Dispose();
        sources.Clear();
    }

    public void Dispose()
    {
        finished = true;
        CloseSources();
        foreach (string path in temporary) File.Delete(path);
        temporary.Clear();
        if (createdDirectory != null && Directory.Exists(createdDirectory) &&
            !Directory.EnumerateFileSystemEntries(createdDirectory).Any())
            Directory.Delete(createdDirectory);
        createdDirectory = null;
    }
}
