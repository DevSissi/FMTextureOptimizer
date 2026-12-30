using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private async void ViewPlan(object sender, RoutedEventArgs e)
    {
        if (!CanPlan) return;
        await Run("核对输出清单", async (token, _) =>
        {
            var request = Request();
            var plan = await Task.Run(() => PackJobs.Plan(request), token);
            token.ThrowIfCancellationRequested();
            State("");
            await Ask("输出清单", Scope(plan), details: Describe(plan));
        });
    }

    private static string Scope(JobPlan plan)
    {
        int replaces = plan.Outputs.Count(output => output.Replaces);
        string change = replaces == 0 ? "不替换已有文件" : $"其中 {replaces:N0} 份将替换已有文件";
        return $"共 {plan.Outputs.Length:N0} 份 BIN，{change}。" + (plan.Mode switch
        {
            JobMode.Append => "新图优先，合并前可查看覆盖统计。",
            JobMode.Merge => "下方输入包优先，未列为替换目标的输入包会保留。",
            JobMode.Migrate => "旧版文件会保留。",
            _ => "原图和 XML 保留在原处。"
        });
    }

    private static string Describe(JobPlan plan)
    {
        var text = new StringBuilder();
        var first = plan.Outputs[0];
        if (plan.LowMemory && first.Source != null) text.AppendLine("本次转换使用低内存模式。");
        text.AppendLine("输出位置  " + Path.GetDirectoryName(first.Destination));
        if (first.Source is { VirtualRoot: false } root) text.AppendLine("原图目录  " + root.Root);
        text.AppendLine();
        foreach (var output in plan.Outputs)
        {
            text.AppendLine((output.Replaces ? "替换  " : "新建  ") + Path.GetFileName(output.Destination));
            foreach (var pack in output.Packs) text.AppendLine("  图包  " + pack);
            if (output.Source is { } source)
            {
                foreach (string folder in output.Folders)
                {
                    string display = source.VirtualRoot ? UiFolder.Describe(FolderPath(source, folder)) : UiFolder.Describe(folder);
                    text.AppendLine("  来源  " + display.Replace('/', '\\'));
                }
                text.AppendLine($"  原图  {output.Count:N0} 张  ·  {Size(output.SourceBytes)}");
            }
            text.AppendLine();
        }
        return text.ToString().TrimEnd();
    }

    private static string Results(JobResult[] results, JobMode mode)
    {
        var details = new StringBuilder();
        foreach (var item in results)
        {
            details.AppendLine(item.Destination);
            if (item.OutputBytes == 0) details.AppendLine("  无可用图片，跳过此文件。");
            else if (mode == JobMode.Migrate) details.AppendLine($"  迁移 {item.Preserved:N0} 张  ·  {Size(item.OutputBytes)}");
            else if (item.Stats is { } stats)
            {
                details.AppendLine($"  共 {stats.Images:N0} 张，预计占用 {Size(item.OutputBytes)}");
                if (item.Preserved != 0 || stats.Added != 0)
                    details.AppendLine($"  采用新图 {stats.Added:N0} 张，保留原包 {stats.Retained:N0} 张");
                details.AppendLine($"  同内容复用 {stats.Reused:N0} 次，替换旧图 {stats.Replaced:N0} 张");
                details.AppendLine($"  未确认冲突 {stats.Conflicts:N0} 处，少写入 {Size(stats.SavedBytes)} 纹理数据");
            }
            else details.AppendLine($"  转换 {item.Converted:N0} 张  ·  {Size(item.OutputBytes)}");
            foreach (var issue in item.Skipped)
            {
                string reason = issue.Error switch
                {
                    "UnauthorizedAccessException" => "没有读取权限",
                    "FileNotFoundException" or "DirectoryNotFoundException" => "文件已移动或删除",
                    "Original changed after scanning." => "扫描后原图有变动，请重新扫描",
                    string e when e.StartsWith("WebP decoder unavailable", StringComparison.Ordinal) => "缺少 WebP 所需的 Visual C++ x64 运行库",
                    "Animated WebP is not supported." => "不支持动态 WebP",
                    _ => "无法解码图片或数据校验失败"
                };
                details.AppendLine($"  跳过  {issue.Path}  ·  {reason}");
            }
            foreach (var path in item.Normalized) details.AppendLine($"  {path}  ·  已在内存中兼容处理，原图未修改");
            details.AppendLine();
        }
        return details.ToString().TrimEnd();
    }

    private async void Start(object sender, RoutedEventArgs e)
    {
        bool lowMemory = settings.LowMemory;
        while (CanPlan && active == null && dialog == null && !closing)
        {
            if (Program.GameRunning() &&
                !await Ask("FM27 正在运行", "建议先退出游戏，避免文件占用。", "仍要继续")) return;

            var (failure, images) = await ConvertPacks(lowMemory);
            if (failure == null || mode is not (JobMode.New or JobMode.Separate)) return;
            // 合成时各目录可以一起编码，分包时则只看当前输出实际处理的图片数。
            var choice = await OfferMemoryActions(failure, lowMemory || failure is ImageMemoryException && images <= 1);
            if (choice == null) return;
            lowMemory = choice == RetryLowMemory || settings.LowMemory;
        }
    }

    private Button? retryChoice;

    private void ChooseRetry(object sender, RoutedEventArgs e)
    {
        if (dialog?.TrySetResult(true) == true) retryChoice = (Button)sender;
    }

    private async Task<Button?> OfferMemoryActions(OutOfMemoryException error, bool hideRetry)
    {
        var parent = folders.Length == 1 ? roots.SelectMany(node => node.Selected()).SingleOrDefault() : null;
        bool splitChildren = parent is { Checked: true, CanSplit: true };
        var image = error as ImageMemoryException;
        bool split = image == null && (splitChildren || mode == JobMode.New && folders.Length > 1);
        RetrySeparate.Content = splitChildren ? "按下一级目录分包" : "按目录分别生成";
        RetrySeparate.Visibility = Visible(split);
        RetryLowMemory.Visibility = Visible(!hideRetry);
        OpenImageFolder.Visibility = Visible(image != null);
        OpenImageFolder.Tag = image == null ? null : Path.GetDirectoryName(image.Path);

        string message = ResultText.Text;
        if (image == null && (splitChildren || folders.Length > 1))
            message += "\n\n要逐个生成 BIN，可在目录树里右键点击目录，选“仅选择此目录”。";
        if (!hideRetry) message += "\n低内存模式仅用于这次重试，不会更改设置。";
        retryChoice = null;
        if (!await Ask(StatusText.Text, message, details: notes, editor: MemoryActions)) return null;
        if (retryChoice == RetrySeparate)
        {
            if (splitChildren) SplitFolder(parent!);
            else SwitchMode(JobMode.Separate);
        }
        return retryChoice;
    }

    private Task<(OutOfMemoryException? Error, int Images)> ConvertPacks(bool lowMemory) =>
        Run(UsesFolders ? "转换图包" : "处理图包", async (token, progress) =>
        {
            var request = Request() with { LowMemory = lowMemory };
            var plan = await Task.Run(() => PackJobs.Plan(request), token);
            token.ThrowIfCancellationRequested();
            string scope = Describe(plan);
            if (UsesFolders && !await Ask("确认转换范围", Scope(plan), "开始转换", scope))
            {
                State("转换已取消", "没有写入任何图包。");
                return;
            }

            job = plan.Status;
            var timer = Stopwatch.StartNew();
            using var batch = await Task.Run(() => PackJobs.Prepare(plan, token, progress));
            token.ThrowIfCancellationRequested();
            var completed = batch.Results.Where(result => result.OutputBytes > 0).ToArray();
            int skipped = batch.Results.Sum(item => item.Skipped.Count);
            long total = completed.Sum(item => item.OutputBytes);
            string details = Results(batch.Results, plan.Mode);
            if (completed.Length == 0)
            {
                State("未生成图包", "没有可转换的图片，原文件保持不变。", details: details);
                return;
            }

            bool merge = completed.Any(result => result.Stats != null);
            if (merge || skipped > 0)
            {
                timer.Stop();
                string heading = skipped > 0 ? $"跳过 {skipped:N0} 张图片并继续？" :
                    mode == JobMode.Migrate ? "确认迁移图包" : "确认永久合并";
                string body = $"预计写入 {completed.Length:N0} 份图包，共 {Size(total)}。";
                if (mode == JobMode.Merge) body += "下方输入包优先，未列为替换目标的输入包会保留。";
                if (mode == JobMode.Migrate) body += "原有 1.x 文件会保留。";
                else if (merge) body += "同一资源已被替换且不再使用的旧图将从成品移除。";
                if (skipped > 0) body += "请检查跳过的图片，取消可保留原包。";
                if (plan.Outputs.Any(output => output.Replaces)) body += "请核对下方列出的替换目标。";
                if (!await Ask(heading, body, "确认写入", details + "\n\n" + scope))
                {
                    State("已取消写入", "已有图包和原件均未改动。", details: details);
                    return;
                }
                timer.Start();
            }
            token.ThrowIfCancellationRequested();
            State("校验并写入图包", busy: true);
            await Task.Run(() => batch.Publish(token, progress));
            timer.Stop();
            string result = $"已写入 {completed.Length:N0} 份 BIN，共 {Size(total)}，用时 {timer.Elapsed.TotalSeconds:0.0} 秒。";
            await Completed(mode == JobMode.Migrate ? "迁移完成" : mode is JobMode.Merge or JobMode.Append ? "合并完成" : "转换完成",
                result + "重启 FM27 后加载已安装的图包。", skipped > 0 ? $"跳过 {skipped:N0} 张" : "", details: details);
        });

    private async void DeleteOriginals(object sender, RoutedEventArgs e)
    {
        if (selection == null || !UsesFolders || folders.Length == 0 || active != null || dialog != null) return;
        if (Program.GameRunning())
        {
            await Ask("请先退出 FM27", "游戏正在运行，原图保持不变。");
            return;
        }

        var source = selection;
        await Run("核验原图", async (token, progress) =>
        {
            string output = OutputDirectory;
            if (!Path.IsPathFullyQualified(output)) throw new ArgumentException($"Expected an absolute output path: {output}");
            string? directory = !source.VirtualRoot && Paths.Equals(source.Destination, output) ? null : output;
            using var originals = new OriginalImages();
            State("校验纹理包", "正在核对勾选范围内的原图。旧版图包需逐张核对纹理，可能较慢。", busy: true);
            int imageCount = await Task.Run(() =>
            {
                var input = PackJobs.Filter(source, folders);
                originals.Prepare(input, token, progress, directory);
                return input.Files.Count;
            });
            token.ThrowIfCancellationRequested();
            if (originals.Count == 0)
            {
                State("没有可删除的原图", "仅可删除已成功转换且未改动的原图。请核对勾选范围和图包位置。");
                return;
            }

            string details = string.Join("\n", originals.Groups);
            if (imageCount > originals.Count) details += $"\n另有 {imageCount - originals.Count:N0} 张图片不在删除范围内。";
            if (!await Ask($"永久删除 {originals.Count:N0} 张原图？",
                $"共 {Size(originals.Bytes)}，不会进入回收站。删除后无法使用“恢复原版”，也无法从纹理包还原原图。\n\n" +
                "XML 和图包会保留。依赖原图的插件或皮肤可能无法显示图片。中途停止也无法找回已删除的图片。",
                "永久删除原图", details, destructive: true))
            {
                State("已取消删除", "原图、XML 和纹理包均未改动。");
                return;
            }
            token.ThrowIfCancellationRequested();
            if (Program.GameRunning())
            {
                State("未删除原图", "请先退出 FM27。");
                return;
            }
            CancelButton.Content = "停止";
            State("正在删除原图", "停止后，已经删除的原图无法恢复。", busy: true);
            try
            {
                var skipped = await Task.Run(() => originals.DeleteConfirmed(source.Root, token, progress));
                if (closing) return;
                var latest = await Task.Run(() => source.Roots != null
                    ? Archive.ScanFolders(source.Roots.Values.ToArray(), CancellationToken.None)
                    : Archive.Scan(source.Root, CancellationToken.None));
                BindSource(latest, folders);
                OutputFields();
                PreviewSelection();
                string message = $"已删除 {originals.Deleted:N0} 张原图，保留 XML 和图包。";
                if (originals.Deleted > 0) message += "无法恢复原版。";
                if (skipped.Count > 0) message += $"已跳过 {skipped.Count:N0} 张已改动或无法删除的图片。";
                State(token.IsCancellationRequested ? "已停止删除" : "删除完成", message, details: string.Join("\n", skipped));
            }
            catch (Exception error) when (originals.Deleted > 0)
            {
                State("删除后未能完成操作", $"已删除 {originals.Deleted:N0} 张原图，无法恢复原版。请重新扫描。",
                    error: true, details: error.Message);
            }
        });
    }
}
