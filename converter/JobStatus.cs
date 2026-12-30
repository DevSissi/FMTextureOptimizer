using System.IO;

namespace FMTextureOptimizer.Converter;

// 预处理可能在返回批次前失败。由计划持有状态，界面与命令行在清理之后仍能核对磁盘结果。
internal sealed class JobStatus
{
    internal JobProgress? Progress { get; private set; }
    internal bool Published { get; set; }
    internal bool RolledBack { get; set; }
    internal List<string> UncertainOutputs { get; } = [];
    internal List<string> RetainedFiles { get; } = [];

    internal IProgress<JobProgress> Track(IProgress<JobProgress>? sink) => new Tracker(this, sink);

    private sealed class Tracker(JobStatus status, IProgress<JobProgress>? sink) : IProgress<JobProgress>
    {
        public void Report(JobProgress value)
        {
            status.Progress = value;
            sink?.Report(value);
        }
    }

    internal static bool IsDiskFull(Exception error) => error is IOException && (error.HResult & 0xffff) is 39 or 112;

    internal static Exception Cause(Exception error)
    {
        if (error is AggregateException aggregate)
        {
            var causes = aggregate.Flatten().InnerExceptions.Select(Cause).ToArray();
            return causes.FirstOrDefault(e => e is ImageMemoryException)
                ?? causes.FirstOrDefault(e => e is OutOfMemoryException)
                ?? causes.FirstOrDefault(IsDiskFull)
                ?? causes.FirstOrDefault(e => e is UnauthorizedAccessException)
                ?? causes.FirstOrDefault() ?? error;
        }
        if (error is not OutOfMemoryException && error.InnerException is { } inner)
        {
            var cause = Cause(inner);
            if (cause is OutOfMemoryException or UnauthorizedAccessException || IsDiskFull(cause)) return cause;
        }
        return error;
    }

    // 文件名只能说明可能的来源，不能证明任务已结束或备份已失效。此处只查输出位置，不递归。
    internal static string[] FindLeftovers(string directory)
    {
        var found = new List<string>();
        void Scan(string folder, string prefix, bool legacy)
        {
            try
            {
                var paths = legacy ? Directory.EnumerateDirectories(folder, prefix + "*")
                    : Directory.EnumerateFiles(folder, prefix + "*");
                foreach (string path in paths)
                {
                    string name = Path.GetFileName(path);
                    int end = prefix.Length + 32;
                    if (name.Length <= end || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        !Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _)) continue;
                    string suffix = name[end..];
                    if (suffix.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ||
                        suffix.Equals(legacy ? ".old" : ".tmp.old", StringComparison.OrdinalIgnoreCase))
                        found.Add(path);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 非必需的提醒。不可列举的目录不影响直接读写已知路径。
            }
        }

        directory = Path.TrimEndingDirectorySeparator(directory);
        string legacyPrefix = PackLayout.Current.Folder + ".";
        Scan(directory, ".fmto-", false);
        Scan(directory, legacyPrefix, true);
        if (PackLayout.Current.IsOutput(Path.GetFileName(directory)) && Path.GetDirectoryName(directory) is { } parent)
            Scan(parent, legacyPrefix, true);
        return found.ToArray();
    }
}
