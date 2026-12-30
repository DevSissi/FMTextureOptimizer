using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private const string MergeNotice = "合并序号越大，优先级越高。未列为替换目标的输入包会保留。";

    private async void ViewPlan(object sender, RoutedEventArgs e)
    {
        if (!CanPlan) return;
        await Run("核对输出清单", async (token, _) =>
        {
            var request = Request();
            var plan = await Task.Run(() => PackJobs.Plan(request), token);
            token.ThrowIfCancellationRequested();
            State("");
            var checklist = new ChecklistWindow(this, Scope(plan), ChecklistRows(plan, request.Source).ToArray());
            using var registration = token.Register(() => Dispatcher.InvokeAsync(checklist.Close));
            checklist.ShowDialog();
        });
    }

    private static string Scope(JobPlan plan)
    {
        int replaces = plan.Outputs.Count(output => output.Replaces);
        string change = replaces == 0 ? "不替换已有文件" : $"其中 {replaces:N0} 份将替换已有文件";
        return $"共 {plan.Outputs.Length:N0} 份 BIN，{change}。" + (plan.Mode switch
        {
            JobMode.Append => "新图优先，合并前可查看覆盖统计。",
            JobMode.Merge => MergeNotice,
            JobMode.Migrate => "旧版文件会保留。",
            _ => "原图和 XML 保留在原处。"
        });
    }

    // 清单、复制和写入确认均按实际分包范围展示，避免把已拆出的子目录再次列入父包。
    private static IEnumerable<ChecklistRow> ChecklistRows(JobPlan plan, Selection? source)
    {
        if (source != null)
        {
            string compression = plan.Compression == CompressionMode.Space ? "空间优先" : "性能优先";
            if (plan.LowMemory) compression += "  ·  低内存模式";
            if (plan.Mode == JobMode.Append) compression += "（仅用于本次新增的原图，原包纹理不重新编码）";
            yield return new("压缩方式", compression);
        }
        yield return new("输出位置", Path.GetDirectoryName(plan.Outputs[0].Destination)!);
        if (source is { VirtualRoot: false }) yield return new("原图目录", source.Root);
        foreach (var output in plan.Outputs)
        {
            yield return new(output.Replaces ? "替换" : "新建", Path.GetFileName(output.Destination),
                output.Replaces, source == null ? "" : $"原图 {output.Count:N0} 张  ·  {Size(output.SourceBytes)}",
                output.Destination);
            for (int i = 0; i < output.Packs.Length; i++)
                yield return new(output.Packs.Length == 1 ? "输入图包" : $"图包 {i + 1}", output.Packs[i]);
            if (source == null) continue;
            foreach (string folder in output.Folders)
            {
                string path = source.VirtualRoot ? FolderPath(source, folder) : folder;
                yield return new("来源", UiFolder.Describe(path).Replace('/', '\\'));
            }
        }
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
        bool lowMemory = LowMemory.IsChecked == true;
        while (CanPlan && active == null && dialog == null && !closing)
        {
            if (Program.GameRunning() &&
                !await Ask("FM27 正在运行", "建议先退出游戏，避免文件占用。", "仍要继续")) return;

            var (failure, status) = await ConvertPacks(lowMemory);
            if (failure == null || status == null || !UsesFolders || closing) return;
            if (failure is not OutOfMemoryException && status.Outputs.Count < 2) return;
            var choice = await OfferRecovery(failure, status, lowMemory);
            if (choice == null) return;
            lowMemory = choice == RetryLowMemory || LowMemory.IsChecked == true;
        }
    }

    private Button? retryChoice;

    private void ChooseRetry(object sender, RoutedEventArgs e)
    {
        if (dialog?.TrySetResult(true) == true) retryChoice = (Button)sender;
    }

    private void ToggleRecoveryDetails(object sender, RoutedEventArgs e)
    {
        bool show = RecoveryDetails.Visibility != Visibility.Visible;
        RecoveryDetails.Visibility = Visible(show);
        RecoveryMore.Content = show ? "收起处理明细" : "查看处理明细";
        if (show) RecoveryDetails.ScrollToHome();
    }

    private static string OutputState(JobOutputState state) => state switch
    {
        JobOutputState.Pending => "等待处理",
        JobOutputState.Preparing => "准备中断",
        JobOutputState.Prepared => "已准备，未保存",
        JobOutputState.Staged => "仅暂存，未保存",
        JobOutputState.Skipped => "没有可用图片，已跳过",
        JobOutputState.Failed => "处理失败",
        JobOutputState.Cancelled => "已取消",
        JobOutputState.Committed => "已保存",
        JobOutputState.RolledBack => "已回滚",
        JobOutputState.Uncertain => "待核对",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    private static string InterruptedDetails(JobStatus status, string details)
    {
        var text = new StringBuilder(details);
        if (details.Length > 0) text.AppendLine().AppendLine();
        foreach (var (path, output) in status.Outputs)
            text.AppendLine($"{OutputState(output.State)}  {path}");
        return text.ToString().TrimEnd();
    }

    private void RecoveryProgress(JobStatus status, bool showSteps, bool memory)
    {
        int current = status.Progress?.Phase switch
        {
            Phase.Encoding => 0,
            Phase.Mapping => 1,
            Phase.Indexing => 2,
            Phase.Verifying or Phase.Publishing => 3,
            _ => -1
        };
        RecoverySteps.Visibility = Visible(showSteps && current >= 0);
        string[] labels = ["图片处理", "整理映射", "写入索引", "校验保存"];
        RecoverySteps.ItemsSource = labels.Select((label, i) => new
        {
            Label = label, Mark = i < current ? "✓" : i == current ? "!" : (i + 1).ToString(),
            First = i == 0, Last = i == labels.Length - 1, Done = i < current, Failed = i == current
        });

        RecoveryOutputs.Visibility = Visible(status.Outputs.Count > 1);
        RecoveryOutputs.ItemsSource = status.Outputs.Select(item => new
        {
            Path = item.Key, Name = Path.GetFileName(item.Key), Count = $"已选 {item.Value.Count:N0} 张",
            Status = memory && item.Value.State == JobOutputState.Failed ? "内存不足" : OutputState(item.Value.State),
            Failed = item.Value.State is JobOutputState.Failed or JobOutputState.Uncertain,
            Saved = item.Value.State == JobOutputState.Committed
        });
    }

    private async Task<Button?> OfferRecovery(Exception error, JobStatus status, bool lowMemory)
    {
        var progress = status.Progress;
        bool multiple = status.Outputs.Count > 1;
        string name = Path.GetFileName(status.CurrentOutput ?? (multiple ? null : status.Outputs.Keys.Single())) ?? "";
        bool memory = error is OutOfMemoryException;
        var image = error as ImageMemoryException;
        bool uncertain = status.UncertainOutputs.Count > 0 || status.Outputs.Values.Any(item =>
            item.State is JobOutputState.Uncertain or JobOutputState.Committed);
        bool retry = memory && mode is (JobMode.New or JobMode.Separate) && !status.Published && !uncertain;
        if (image != null)
        {
            RecoveryPath.Text = Path.GetFullPath(image.Path);
            RecoverySize.Text = image.Width > 0 && image.Height > 0 ? $"{image.Width:N0} × {image.Height:N0} px" : "未能读取图片尺寸";
            RecoveryImageNote.Text = uncertain ? "原图未改动。请核对图包和备份。" : $"原图未改动，{name} 未保存。";
            OpenImageFolder.Tag = Path.GetDirectoryName(RecoveryPath.Text);
        }
        string title = StatusText.Text, message = ResultText.Text;
        if (!uncertain && memory)
        {
            title = multiple ? $"分包中断，{status.Outputs.Count:N0} 个目标均未保存" :
                image != null ? "转换图片时内存不足" : $"内存不足，未能生成 {name}";
            string context = multiple ? name + " " : "";
            if (image != null)
            {
                message = $"{context}已处理 {image.Processed:N0} 张图片，转换这张图片时内存不足。分包无法降低单张图片的内存占用。";
            }
            else
            {
                string stage = progress == null ? "准备图包" : progress.Phase == Phase.Mapping ? "整理 XML 映射" : PhaseName(progress.Phase);
                if (progress is { Phase: Phase.Mapping or Phase.Indexing })
                    context += $"已处理 {progress.Current:N0} 张图片，";
                message = $"{context}{stage}时内存不足。原图未改动。{Unpublished(status)}";
            }
            if (multiple) message += "分包全部校验后才一起保存。重试会重新处理整批。";
            if (status.RetainedFiles.Count > 0) message += "留有临时文件或备份，请查看明细。";
        }
        RecoveryProgress(status, !multiple && image == null, memory);
        RecoveryImage.Visibility = Visible(image != null);
        OpenImageFolder.Visibility = Visible(image != null);

        // 分包各自编码。只有失败包本身有多张图片时，降低并发才可能缓解该图片的内存压力。
        RetryLowMemory.Visibility = Visible(retry && !lowMemory &&
            (image == null || progress is { Phase: Phase.Encoding, Total: > 1 }));
        RetryHint.Text = multiple ? "保留勾选和输出位置，仅本次逐张处理，画质不变。" :
            $"仍生成 {name}，保留勾选和输出位置。仅本次逐张处理，画质不变。";

        UiFolder? parent = null;
        RetrySeparate.Visibility = Visibility.Collapsed;
        if (retry && image == null)
        {
            if (outputGroups.Length == 1)
                parent = roots.SelectMany(node => node.DescendantsAndSelf())
                    .FirstOrDefault(node => node.Key == outputGroups[0].Key && node.CanSplit);
            if (parent != null || mode == JobMode.New && outputGroups.Length > 1)
            {
                var groups = parent == null ? outputGroups : UiFolder.OutputGroups(roots, parent);
                var names = SplitNames(groups);
                string sample = string.Join("、", names.Take(3));
                if (names.Length > 3) sample += $" 等 {names.Length:N0} 个文件";
                SplitTitle.Text = parent == null ? "按目录分别生成" : "按下一级目录分包";
                SplitHint.Text = $"改为 {sample}。先核对清单，再写入。";
                RetrySeparate.Visibility = Visibility.Visible;
            }
            else if (multiple) message += "也可返回目录树，点“仅选”逐个转换。";
        }
        retryChoice = null;
        if (!await Ask(title, message, details: notes, editor: MemoryActions)) return null;
        if (retryChoice == RetrySeparate)
        {
            if (parent != null) SplitFolder(parent);
            else SwitchMode(JobMode.Separate);
        }
        return retryChoice;
    }

    private Task<(Exception? Error, JobStatus? Status)> ConvertPacks(bool lowMemory) =>
        Run("正在准备图包", async (token, progress) =>
        {
            var request = Request() with { LowMemory = lowMemory };
            var plan = await Task.Run(() => PackJobs.Plan(request), token);
            token.ThrowIfCancellationRequested();
            string scope = ChecklistRow.Describe(ChecklistRows(plan, request.Source));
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
                if (mode == JobMode.Merge) body += MergeNotice;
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

    private async void DeleteOriginals(object sender, RoutedEventArgs e) => await DeleteScope(folders);

    private async Task DeleteScope(string[] keys)
    {
        if (selection == null || !UsesFolders || keys.Length == 0 || active != null || dialog != null) return;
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
            State("校验纹理包", "正在核对原图。旧版图包需逐张核对纹理，可能较慢。", busy: true);
            int imageCount = await Task.Run(() =>
            {
                var input = PackJobs.Filter(source, keys);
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
