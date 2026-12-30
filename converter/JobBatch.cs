using System.IO;

namespace FMTextureOptimizer.Converter;

/// <summary>
/// 一批输出共享确认和提交边界。合并计划借用打开的输入包，取消或不发布时直接释放此对象。
/// 所有成品通过回读校验后才修改目标文件。
/// </summary>
internal sealed class JobBatch(JobStatus status) : IDisposable
{
    private sealed record Pending(JobOutput Output, string Staging, MergePlan? Merge, JobResult Result)
    {
        internal string Backup { get; } = Staging + ".old";
        internal JobStamp? Committed { get; set; }
    }

    private readonly List<Pending> pending = [];
    private readonly List<IBinSource> sources = [];
    private readonly Dictionary<string, JobStamp?> temporary = [];
    private string? createdDirectory;
    private bool finished;

    internal JobResult[] Results { get; private set; } = [];
    internal List<string> RetainedPacks { get; } = [];

    internal void Prepare(JobPlan plan, CancellationToken token, IProgress<JobProgress>? progress)
    {
        progress = status.Track(progress);
        var results = new List<JobResult>();
        foreach (var output in plan.Outputs)
        {
            token.ThrowIfCancellationRequested();
            status.Begin(output.Destination);
            output.CheckDestination();
            if (output.Replaces && !output.Packs.Contains(output.Destination, StringComparer.OrdinalIgnoreCase))
            {
                progress.Report(new(Phase.CheckingOriginals, 0, 0, output.Destination));
                CheckOriginals(output, token, progress);
            }
            var result = PrepareOutput(plan, output, token, progress);
            results.Add(result);
            // 合并明细要等用户确认后才写到最终暂存文件。
            status.Finish(output.Destination, result.OutputBytes == 0 ? JobOutputState.Skipped :
                pending[^1].Merge == null ? JobOutputState.Staged : JobOutputState.Prepared);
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

    private BinWriter BeginWrite(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
            createdDirectory = directory;
        }
        // 只有 CreateNew 成功后才归本批次所有，创建冲突时不能清掉别人的文件。
        var writer = new BinWriter(path);
        temporary.Add(path, null);
        return writer;
    }

    private IBinSource Open(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IBinSource source = Directory.Exists(path) ? PackManagement.OpenLegacy(path, token) : BinFile.Open(path);
        sources.Add(source);
        return source;
    }

    private JobResult PrepareOutput(JobPlan plan, JobOutput output, CancellationToken token,
        IProgress<JobProgress> progress)
    {
        string directory = Path.GetDirectoryName(output.Destination)!;
        var inputs = new List<IBinSource>();
        long sourceBytes = output.SourceBytes;
        foreach (string pack in output.Packs)
        {
            progress.Report(new(Phase.PriorPack, inputs.Count, output.Packs.Length, pack));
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
            encoded = Archive.Encode(selection, () => BeginWrite(staging), token, progress, plan.LowMemory,
                plan.Compression);
            if (encoded.Converted == 0)
                return new(output.Destination, 0, 0, sourceBytes, 0, encoded.Skipped, encoded.Normalized, null);
            temporary[staging] = JobStamp.Read(staging);
            if (inputs.Count != 0 || compact)
            {
                progress.Report(new(Phase.Merging, 0, 0, output.Destination));
                inputs.Add(Open(staging, token));
            }
        }

        MergePlan? merge = null;
        MergeStats? stats = null;
        if (inputs.Count > 0)
        {
            if (output.Source == null) progress.Report(new(Phase.Merging, 0, 0, output.Destination));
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
            {
                merge = null;
                inputs[0].Dispose();
                sources.RemoveAt(sources.Count - 1);
            }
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
        try
        {
            progress = status.Track(progress);
            VerifyOutputs(token, progress);
            CloseSources();
            Commit(token, progress);
        }
        catch (Exception error)
        {
            status.Interrupted(error);
            throw;
        }
        Dispose();
    }

    private void VerifyOutputs(CancellationToken token, IProgress<JobProgress> progress)
    {
        foreach (var item in pending)
        {
            token.ThrowIfCancellationRequested();
            status.Begin(item.Output.Destination);
            item.Output.CheckDestination();
            if (item.Merge != null)
            {
                progress.Report(new(Phase.Merging, 0, 0, item.Output.Destination));
                using var writer = BeginWrite(item.Staging);
                item.Merge.Write(writer, token, progress, item.Output.Destination);
                temporary[item.Staging] = JobStamp.Read(item.Staging);
            }
            progress.Report(new(Phase.Verifying, 0, 0, item.Output.Destination));
            var verified = PackManagement.VerifyStaged(item.Staging, token, progress, item.Output.Destination);
            if (verified.Bytes != item.Result.OutputBytes ||
                verified.Count != (item.Result.Stats?.Images ?? item.Result.Converted))
                throw new InvalidDataException($"Output does not match the plan: {item.Output.Destination}");
            status.Finish(item.Output.Destination, JobOutputState.Staged);
        }
    }

    private static void RequireUnchanged(string path, JobStamp? expected)
    {
        if (expected == null || JobStamp.Read(path) != expected)
            throw new IOException($"File changed during conversion: {path}");
    }

    private void Commit(CancellationToken token, IProgress<JobProgress> progress)
    {
        int committed = 0;
        try
        {
            foreach (var item in pending)
            {
                string destination = item.Output.Destination;
                status.Begin(destination);
                progress.Report(new(Phase.Publishing, committed, pending.Count, destination));
                token.ThrowIfCancellationRequested();
                item.Output.CheckDestination();
                RequireUnchanged(item.Staging, temporary[item.Staging]);
                if (item.Output.Replaces)
                {
                    if (Path.Exists(item.Backup)) throw new IOException($"Backup already exists: {item.Backup}");
                    try { File.Replace(item.Staging, destination, item.Backup); }
                    catch
                    {
                        // Windows 替换失败时旧文件可能已被移到备份名，不能断言目标仍在原处。
                        if (File.Exists(item.Backup))
                        {
                            status.UncertainOutputs.Add(destination);
                            status.RetainedFiles.Add(item.Backup);
                        }
                        throw;
                    }
                }
                else File.Move(item.Staging, destination);
                committed++;
                temporary.Remove(item.Staging);
                item.Committed = JobStamp.Read(destination);
                status.Finish(destination, JobOutputState.Committed);
            }
        }
        catch (Exception error)
        {
            var failures = new List<Exception>();
            bool changed = committed > 0;
            while (committed > 0)
            {
                var item = pending[--committed];
                try
                {
                    RequireUnchanged(item.Output.Destination, item.Committed);
                    if (item.Output.Replaces)
                    {
                        RequireUnchanged(item.Backup, item.Output.Previous);
                        File.Replace(item.Backup, item.Output.Destination, null);
                    }
                    else
                    {
                        File.Move(item.Output.Destination, item.Staging);
                        temporary.Add(item.Staging, item.Committed);
                    }
                    status.Finish(item.Output.Destination, JobOutputState.RolledBack);
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    // 不清理未能复位的备份，继续回滚同批的其他文件。
                    status.UncertainOutputs.Add(item.Output.Destination);
                    status.Finish(item.Output.Destination, JobOutputState.Uncertain);
                    if (item.Output.Replaces && File.Exists(item.Backup))
                        status.RetainedFiles.Add(item.Backup);
                    failures.Add(new IOException($"Rollback failed: {item.Output.Destination}", rollback));
                }
            }
            if (failures.Count > 0) throw new AggregateException("Could not roll back all outputs.", [error, .. failures]);
            status.RolledBack = changed && status.UncertainOutputs.Count == 0;
            throw;
        }
        status.Published = true;
        foreach (var item in pending)
        {
            if (!item.Output.Replaces) continue;
            if (!RemoveTemporary(item.Backup, item.Output.Previous)) RetainedPacks.Add(item.Backup);
        }
    }

    private bool RemoveTemporary(string path, JobStamp? stamp)
    {
        try
        {
            if (stamp != null) RequireUnchanged(path, stamp);
            File.Delete(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 清理失败单独报告，避免掩盖取消、转换失败或已完成的发布。
            status.RetainedFiles.Add(path);
            return false;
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
        pending.Clear();
        foreach (var (path, stamp) in temporary) RemoveTemporary(path, stamp);
        temporary.Clear();
        if (createdDirectory == null) return;
        try
        {
            if (Directory.Exists(createdDirectory) && !Directory.EnumerateFileSystemEntries(createdDirectory).Any())
                Directory.Delete(createdDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status.RetainedFiles.Add(createdDirectory);
        }
        createdDirectory = null;
    }
}
