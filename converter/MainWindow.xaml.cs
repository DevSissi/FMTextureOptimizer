using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow : Window
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private CancellationTokenSource? active;
    private JobStatus? job;
    private Selection? selection;
    private UiSettings settings = new();
    private string? graphics;
    private bool pathChosen, converting, closing, updating;
    private bool manualOutput, automaticOutput;
    private int pathRevision;
    private string notes = "";
    private string? checkedDirectory;
    private string[] leftovers = [];
    private TaskCompletionSource<bool>? dialog;

    public MainWindow()
    {
        InitializeComponent();
        PrepareWindow();
        VersionLabel.Text = typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
        SwitchMode(JobMode.Separate);
        Loaded += Ready;
    }

    private async void Ready(object sender, RoutedEventArgs e)
    {
        Loaded -= Ready;
        try
        {
            settings = UiSettings.Load();
            LowMemory.IsChecked = settings.LowMemory;
            graphics = await Task.Run(GraphicsFolder.Detect);
            if (pathChosen || closing || !IsLoaded) return;
            if (settings.Source.Length != 0) SetPath(settings.Source);
            else if (graphics != null) SetPath(graphics);
            else SourceFolder.Focus();
        }
        catch (Exception error) { ShowFailure(error, "无法读取启动设置"); }
    }

    internal static string Size(long count)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = count;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    private void State(string label, string result = "", string count = "", double? percent = null,
                       bool busy = false, bool error = false, string details = "")
    {
        StatusText.Text = label;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "Alert" : "Ink");
        ResultText.Text = result;
        ResultText.ToolTip = result;
        ResultText.Visibility = Visible(result.Length > 0);
        ResultText.TextWrapping = busy ? TextWrapping.NoWrap : TextWrapping.Wrap;
        ProgressText.Text = count;
        notes = details;
        DetailsButton.Visibility = Visible(details.Length > 0);
        StatusRow.Visibility = Visible(label.Length > 0);
        WorkProgress.Visibility = Visible(busy);
        WorkProgress.IsIndeterminate = busy && percent == null;
        WorkProgress.Value = percent ?? 0;
    }

    private Exception ShowFailure(Exception error, string title)
    {
        static string DetailsFor(Exception failure) => failure is ImageMemoryException image
            ? $"转换图像时内存不足，已处理 {image.Processed:N0} 张。\n{Path.GetFullPath(image.Path)}{Dimensions(image)}" : failure.Message;
        static string Dimensions(ImageMemoryException image) =>
            image.Width > 0 && image.Height > 0 ? $"（{image.Width} × {image.Height}）" : "";

        var cause = JobStatus.Cause(error);
        string details = error is AggregateException aggregate
            ? string.Join("\n", aggregate.Flatten().InnerExceptions.Select(DetailsFor)) : DetailsFor(error);
        if (cause is ImageMemoryException image)
            title = $"转换图像时内存不足  ·  {Path.GetFileName(image.Path)}{Dimensions(image)}";
        else if (job?.Progress is { } progress)
        {
            string stage = PhaseName(progress.Phase);
            title = stage + "未完成";
            details = $"{stage}  {Counter(progress)}\n{progress.Path}\n\n{details}";
        }
        string info = cause switch
        {
            ImageMemoryException => "请关闭占用内存较多的程序。若单独转换这张图片仍失败，请在可用内存更多的电脑上转换。",
            OutOfMemoryException => "内存不足。请关闭占用内存较多的程序，或减少一次处理的内容。",
            PackConflictException => "当前目录同时有新旧纹理包，请先将其中一份移到其他位置。",
            JobReplacementException => "已有图包的原图或 XML 不完整。请另存为新文件，或选择“追加到已有 BIN”保留旧图。",
            MissingOriginalException => "缺少原图或 XML，无法恢复原版。请从备份补回原件后重新扫描。",
            DirectoryNotFoundException => "找不到这个文件夹，请检查路径。",
            UnauthorizedAccessException => "无法访问文件夹或其中的文件，请检查读写权限。",
            DllNotFoundException or BadImageFormatException => "运行库加载失败，请检查转换器和 Windows x64 运行库。",
            IOException e when JobStatus.IsDiskFull(e) => "磁盘空间不足，请腾出空间后重试。",
            IOException => "文件读写失败，请检查目录或退出游戏后重试。",
            ArgumentException => "请检查输入路径和文件名。同一位置的输出文件不能重名。",
            _ => "请查看处理明细。"
        };
        if (job is { UncertainOutputs.Count: > 0 })
        {
            title = "无法确认部分图包是否已恢复";
            info = "请保留备份并核对明细中的文件。" + info;
            details = "需要核对的文件\n" + string.Join("\n", job.UncertainOutputs) + "\n\n" + details;
        }
        else if (job?.Published == true)
        {
            title = "图包已保存，后续处理未完成";
            info = "请先查看输出目录，无需重复转换。";
        }
        else if (job != null) info += Unpublished(job);
        if (job != null) details = InterruptedDetails(job, details);
        State(title, info, error: true, details: details);
        return cause;
    }

    private static string Unpublished(JobStatus status) =>
        status.RolledBack ? "已撤销本次写入，原有图包已恢复。" : "本次未保存新包，也未替换原包。";

    private static string PhaseName(Phase phase) => phase switch
    {
        Phase.Scanning => "扫描图像",
        Phase.PriorPack => "核对已有纹理包",
        Phase.Encoding => "转换图像",
        Phase.Mapping => "整理映射",
        Phase.Indexing => "写入索引",
        Phase.Merging => "合并纹理包",
        Phase.Verifying => "校验纹理包",
        Phase.CheckingOriginals => "核验原件",
        Phase.Restoring => "核对原件",
        Phase.DeletingOriginals => "正在删除原图",
        Phase.Publishing => "保存纹理包",
        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    };

    private static string Counter(JobProgress msg)
    {
        string count = msg.Total == 0 ? msg.Current == 0 ? "" : $"{msg.Current:N0} 张" : $"{msg.Current:N0} / {msg.Total:N0}";
        return msg.Skipped > 0 ? count + $"  ·  跳过 {msg.Skipped:N0}" : count;
    }

    private IProgress<JobProgress> Updates(CancellationTokenSource current) =>
        new Progress<JobProgress>(msg =>
        {
            if (current != active || current.IsCancellationRequested || dialog != null) return;
            State(PhaseName(msg.Phase), msg.Path, Counter(msg), msg.Total == 0 ? null : 100.0 * msg.Current / msg.Total, busy: true);
        });

    private void Buttons()
    {
        bool running = active != null;
        Body.IsEnabled = !converting && dialog == null;
        CancelButton.Visibility = Visible(running);
        CancelButton.IsEnabled = running && !active!.IsCancellationRequested;
        ConvertButton.Visibility = Visible(!running);
        ConvertButton.IsEnabled = !running && CanPlan;
        ConversionTotals.Visibility = Visible(!managing);
        ManageSummary.Visibility = Visible(managing && !running);
        RestoreButton.Visibility = Visible(!running && managing);
        RestoreButton.IsEnabled = installed.Any(p => p.Enabled);
        DeleteOriginalsButton.Visibility = Visible(!running && !managing && UsesFolders && folders.Length > 0 &&
            (installed.Any(p => p.Enabled && p.Valid) || Directory.Exists(OutputPath.Text)));
        string? directory = running ? null : OpenDirectory;
        OpenButton.Visibility = Visible(!managing && Directory.Exists(directory));
        if (!Paths.Equals(checkedDirectory, directory)) _ = CheckLeftovers(directory);
        PlanButton.IsEnabled = !running && CanPlan;
        PlanButton.Visibility = Visible(!running && !managing);
        RefreshButton.IsEnabled = !string.IsNullOrWhiteSpace(SourceFolder.Text);
        ManageButton.IsEnabled = ConvertTab.IsEnabled = !running;
        ModeRow.IsEnabled = !running;
        CompressionBar.IsEnabled = !running;
        SampleButton.IsEnabled = !running && selection != null && folders.Length > 0;
        ChildrenButton.IsEnabled = !running;
        SettingsButton.IsEnabled = !running;
    }

    // 扫描允许输入新路径。写入、核验和管理操作从开始到最后一次刷新都使用同一份选择。
    private async Task<(Exception? Error, JobStatus? Status)> Run(string label,
        Func<CancellationToken, IProgress<JobProgress>, Task> action)
    {
        if (active != null || dialog != null || closing) return default;
        using var current = new CancellationTokenSource();
        active = current;
        converting = true;
        Buttons();
        State(label, busy: true);
        try { await action(current.Token, Updates(current)); }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            State("操作已取消", job == null ? "" : Unpublished(job),
                details: job == null ? "" : InterruptedDetails(job, ""));
        }
        catch (Exception error)
        {
            var cause = ShowFailure(error, label + "未完成");
            if (job is { Published: false } && !current.IsCancellationRequested)
                return (cause, job);
        }
        finally
        {
            // 取消确认或准备失败时，由批次释放临时文件。此时才知道哪些文件未能清理。
            if (job is { RetainedFiles.Count: > 0 })
                State(StatusText.Text, "留有临时文件或备份，请查看明细。" + ResultText.Text, ProgressText.Text,
                    error: true, details: "本次保留的文件\n" + string.Join("\n", job.RetainedFiles) + "\n\n" + notes);
            job = null;
            End(current);
        }
        return default;
    }

    private void Cancel(object sender, RoutedEventArgs e) => Stop();
    private void Exit(object sender, RoutedEventArgs e) => Close();

    private void Stop()
    {
        active?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "正在取消…";
    }

    private void End(CancellationTokenSource current)
    {
        if (current != active) return;
        active = null;
        converting = false;
        CancelButton.Content = "取消";
        Buttons();
        if (closing) Dispatcher.InvokeAsync(Close);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        preview?.Cancel();
        estimating?.Cancel();
        closing = true;
        dialog?.TrySetResult(false);
        if (active == null) return;
        e.Cancel = true;
        Stop();
    }

    private string? OpenDirectory => managing ? CurrentPack?.Directory : OutputDirectory;

    private void ChangeLowMemory(object sender, RoutedEventArgs e)
    {
        settings = settings with { LowMemory = LowMemory.IsChecked == true };
        try { settings.Save(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            State("当前选项已生效", "无法保存到下次启动。", error: true, details: error.Message);
        }
    }

    private void ChooseOutput(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择 BIN 输出位置", InitialDirectory = OutputDirectory };
        if (picker.ShowDialog(this) != true) return;
        manualOutput = true;
        OutputPath.Text = picker.FolderName;
    }

    private void AutomaticOutput(object sender, RoutedEventArgs e)
    {
        manualOutput = false;
        automaticOutput = true;
        updating = true;
        OutputPath.Text = selection != null ? DefaultDirectory(selection) :
            graphics != null ? PackLayout.Current.At(graphics) : CurrentPack?.Directory ?? "";
        updating = false;
        RefreshOutputDirectory();
    }

    private void OutputChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized || updating) return;
        manualOutput = true;
        RefreshOutputDirectory();
    }

    private async void RefreshOutputDirectory()
    {
        int revision = ++pathRevision;
        OutputList.ItemsSource = null;
        UpdateOutput();
        if (active != null || !Path.IsPathFullyQualified(OutputDirectory)) return;
        string output = OutputDirectory;
        try
        {
            await Task.Delay(300);
            if (revision != pathRevision || active != null || closing) return;
            var input = selection;
            var external = addedPacks.ToArray();
            var contents = await Task.Run(() => ReadPacks(input, output, CancellationToken.None, external));
            if (revision != pathRevision || active != null || closing || selection != input || !Paths.Equals(output, OutputDirectory)) return;
            installed = contents.Installed;
            extras.Clear();
            extras.AddRange(contents.Others);
            ListPacks();
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or OutOfMemoryException)
        {
            if (revision == pathRevision && active == null && !closing) ShowFailure(error, "无法读取输出位置");
        }
    }

    private async Task CheckLeftovers(string? directory)
    {
        checkedDirectory = directory;
        LeftoversButton.Visibility = Visibility.Collapsed;
        if (directory == null || !Path.IsPathFullyQualified(directory)) return;
        // 输出位置也可手输，等用户停下再枚举。处理期间不把本次临时包当成历史文件。
        await Task.Delay(275);
        if (closing || !Paths.Equals(directory, checkedDirectory)) return;
        var found = await Task.Run(() => JobStatus.FindLeftovers(directory));
        if (closing || !Paths.Equals(directory, checkedDirectory) || found.Length == 0) return;
        leftovers = found;
        LeftoversButton.Content = $"发现 {found.Length:N0} 个临时项或备份，查看位置…";
        LeftoversButton.Visibility = Visibility.Visible;
    }

    private async void ShowLeftovers(object sender, RoutedEventArgs e)
    {
        LeftoverFolders.ItemsSource = leftovers.Select(Path.GetDirectoryName).Distinct(Paths);
        await Ask("临时文件与备份",
            "这些文件或目录可能来自中断的转换，也可能仍在使用。后缀为 .old 或 .tmp.old 的项目可能是旧包备份，请先核对，不要直接删除。",
            details: string.Join("\n", leftovers), editor: LeftoverFolders);
    }

    private void Open(object sender, RoutedEventArgs e)
    {
        string? path = ((FrameworkElement)sender).Tag as string ?? OpenDirectory;
        if (!Directory.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Win32Exception error) { ShowFailure(error, "无法打开文件夹"); }
    }

    private void ShowDetails(object sender, RoutedEventArgs e) => _ = Ask("处理明细", "", null, notes);

    private async Task<bool> Ask(string heading, string body, string? action = null, string details = "",
                                 bool destructive = false, FrameworkElement? editor = null)
    {
        if (dialog != null || closing) return false;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog = pending;
        var previousFocus = Keyboard.FocusedElement;
        Body.IsEnabled = Footer.IsEnabled = StatusPanel.IsEnabled = false;
        bool recovery = editor == MemoryActions;
        StandardDialog.Visibility = Visible(!recovery);
        if (recovery)
        {
            RecoveryTitle.Text = heading;
            RecoverySummary.Text = body;
            RecoveryDetails.Text = details;
            RecoveryDetails.Visibility = Visibility.Collapsed;
            RecoveryMore.Content = "查看处理明细";
        }
        else
        {
            DialogTitle.Text = heading;
            DialogBody.Text = body;
            DialogBody.Visibility = Visible(body.Length > 0);
            DialogReject.Visibility = Visible(action != null);
            DialogReject.Content = editor == SampleTable ? "关闭" : "取消";
            DialogAccept.Content = action ?? "关闭";
            DialogAccept.SetResourceReference(Control.BackgroundProperty, destructive ? "Alert" : "Fill");
            Details.Text = details;
            Details.Visibility = Visible(details.Length > 0);
            Details.ScrollToHome();
        }
        if (editor != null) editor.Visibility = Visibility.Visible;
        Reveal(DialogOverlay);
        (recovery ? RecoveryBack : action == null ? DialogAccept : DialogReject).Focus();
        bool result = await pending.Task;
        DialogOverlay.Visibility = Visibility.Collapsed;
        if (editor != null) editor.Visibility = Visibility.Collapsed;
        if (recovery)
        {
            RecoveryOutputs.ItemsSource = null;
            RecoveryDetails.Clear();
            StandardDialog.Visibility = Visibility.Visible;
        }
        Footer.IsEnabled = StatusPanel.IsEnabled = true;
        Body.IsEnabled = !converting;
        dialog = null;
        if (previousFocus != null && !closing) Keyboard.Focus(previousFocus);
        return result && !closing;
    }

    private void Accept(object sender, RoutedEventArgs e) => dialog?.TrySetResult(true);
    private void Reject(object sender, RoutedEventArgs e) => dialog?.TrySetResult(false);

    private void ChooseSetting(object sender, RoutedEventArgs e)
    {
        var field = (string)((Button)sender).Tag == "source" ? DefaultSource : DefaultOutput;
        var picker = new OpenFolderDialog { Title = "选择默认文件夹", InitialDirectory = field.Text };
        if (picker.ShowDialog(this) == true) field.Text = picker.FolderName;
    }

    private async void Settings(object sender, RoutedEventArgs e)
    {
        pathChosen = true;
        DefaultSource.Text = settings.Source;
        DefaultOutput.Text = settings.Output;
        DefaultAll.IsChecked = settings.SelectAll;
        if (!await Ask("设置", "", "保存", editor: Options)) return;
        try
        {
            static string Setting(string path)
            {
                string value = path.Trim().Trim('"');
                return value.Length == 0 ? "" : Path.GetFullPath(value);
            }
            var next = new UiSettings(Setting(DefaultSource.Text), Setting(DefaultOutput.Text),
                DefaultAll.IsChecked == true, LowMemory.IsChecked == true);
            next.Save();
            settings = next;
            automaticOutput = false;
            State("设置已保存", "重新打开文件夹后应用目录和勾选设置。");
            if (selection == null && settings.Source.Length > 0) SetPath(settings.Source);
        }
        catch (Exception error) { ShowFailure(error, "设置未保存"); }
    }
}
