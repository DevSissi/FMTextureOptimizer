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
    private Selection? selection;
    private UiSettings settings = new();
    private string? graphics;
    private bool pathChosen, converting, closing, updating;
    private string notes = "";
    private TaskCompletionSource<bool>? dialog;

    public MainWindow()
    {
        InitializeComponent();
        PrepareWindow();
        ModeBox.SelectedIndex = 0;
        Loaded += Ready;
    }

    private async void Ready(object sender, RoutedEventArgs e)
    {
        Loaded -= Ready;
        try
        {
            settings = UiSettings.Load();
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

    private void ShowFailure(Exception error, string title)
    {
        string details = error.Message;
        if (error is AggregateException aggregate)
        {
            var errors = aggregate.Flatten().InnerExceptions;
            details = string.Join("\n", errors.Select(item => item.Message));
            error = errors[0];
        }
        string info = error switch
        {
            PackConflictException => "当前目录同时有新旧纹理包，请先将其中一份移到其他位置。",
            JobReplacementException => "已有图包的原图或 XML 不完整。请另存为新文件，或选择“合并到已有 BIN”保留旧图。",
            MissingOriginalException => "缺少原图或 XML，无法恢复原版。请从备份补回原件后重新扫描。",
            DirectoryNotFoundException => "找不到这个文件夹，请检查路径。",
            UnauthorizedAccessException => "无法访问文件夹或其中的文件，请检查读写权限。",
            DllNotFoundException or BadImageFormatException => "运行库加载失败，请检查转换器和 Windows x64 运行库。",
            IOException e when (e.HResult & 0xffff) is 39 or 112 => "磁盘空间不足，请腾出空间后重试。",
            IOException => "文件读写失败，请检查目录或退出游戏后重试。",
            ArgumentException => "请检查输入路径和文件名。同一位置的输出文件不能重名。",
            _ => "请查看处理明细。"
        };
        State(title, info, error: true, details: details);
    }

    private IProgress<JobProgress> Updates(CancellationTokenSource current) =>
        new Progress<JobProgress>(msg =>
        {
            if (current != active || current.IsCancellationRequested || dialog != null) return;
            var text = msg.Phase switch
            {
                Phase.Scanning => "扫描图像",
                Phase.PriorPack => "核对已有纹理包",
                Phase.Encoding => "转换图像",
                Phase.Mapping => "整理映射",
                Phase.Merging => "合并纹理包",
                Phase.Verifying or Phase.CheckingOriginals => "校验纹理包",
                Phase.Restoring => "核对原件",
                Phase.DeletingOriginals => "正在删除原图",
                _ => "保存纹理包"
            };
            string counter = msg.Total == 0 ? msg.Current == 0 ? "" : $"{msg.Current:N0} 张" : $"{msg.Current:N0} / {msg.Total:N0}";
            if (msg.Skipped > 0) counter += $"  ·  跳过 {msg.Skipped:N0}";
            State(text, msg.Path, counter, msg.Total == 0 ? null : 100.0 * msg.Current / msg.Total, busy: true);
        });

    private void Buttons()
    {
        bool running = active != null;
        Body.IsEnabled = !converting && dialog == null;
        CancelButton.Visibility = Visible(running);
        CancelButton.IsEnabled = running && !active!.IsCancellationRequested;
        ConvertButton.Visibility = Visible(!running && !managing);
        ConvertButton.IsEnabled = !running && CanPlan;
        BackButton.Visibility = Visible(!running && managing);
        RestoreButton.Visibility = Visible(!running && installed.Any(p => p.Enabled));
        DeleteOriginalsButton.Visibility = Visible(!running && !managing && UsesFolders && folders.Length > 0 &&
            (installed.Any(p => p.Enabled && p.Valid) || Directory.Exists(OutputPath.Text)));
        OpenButton.Content = managing ? "打开图包目录" : "打开输出目录";
        OpenButton.Visibility = Visible(!running && Directory.Exists(OpenDirectory));
        PlanButton.IsEnabled = !running && CanPlan;
        RefreshButton.IsEnabled = !string.IsNullOrWhiteSpace(SourceFolder.Text);
        ManageButton.IsEnabled = !running && (selection != null || extras.Count != 0);
        ModeRow.IsEnabled = !running;
        ChildrenButton.IsEnabled = !running;
        SettingsButton.IsEnabled = !running;
    }

    // 扫描允许输入新路径。写入、核验和管理操作从开始到最后一次刷新都使用同一份选择。
    private async Task Run(string label, Func<CancellationToken, IProgress<JobProgress>, Task> action)
    {
        if (active != null || dialog != null || closing) return;
        using var current = new CancellationTokenSource();
        active = current;
        converting = true;
        Buttons();
        State(label, busy: true);
        try { await action(current.Token, Updates(current)); }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { State("操作已取消"); }
        catch (Exception error) { ShowFailure(error, label + "未完成"); }
        finally { End(current); }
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
        closing = true;
        dialog?.TrySetResult(false);
        if (active == null) return;
        e.Cancel = true;
        Stop();
    }

    private string? OpenDirectory => managing ? CurrentPack?.Directory : OutputPath.Text;

    private void Open(object sender, RoutedEventArgs e)
    {
        string? path = OpenDirectory;
        if (!Directory.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Win32Exception error) { ShowFailure(error, "无法打开输出目录"); }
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
        DialogTitle.Text = heading;
        DialogBody.Text = body;
        DialogBody.Visibility = Visible(body.Length > 0);
        DialogReject.Visibility = Visible(action != null);
        DialogAccept.Content = action ?? "关闭";
        DialogAccept.SetResourceReference(Control.BackgroundProperty, destructive ? "Alert" : "Accent");
        Details.Text = details;
        Details.Visibility = Visible(details.Length > 0);
        Details.ScrollToHome();
        if (editor != null) editor.Visibility = Visibility.Visible;
        Reveal(DialogOverlay);
        (action == null ? DialogAccept : DialogReject).Focus();
        bool result = await pending.Task;
        DialogOverlay.Visibility = Visibility.Collapsed;
        if (editor != null) editor.Visibility = Visibility.Collapsed;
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
        if (!await Ask("设置", "下次打开图包文件夹时使用这些选项。", "保存", editor: Options)) return;
        try
        {
            static string Setting(string path)
            {
                string value = path.Trim().Trim('"');
                return value.Length == 0 ? "" : Path.GetFullPath(value);
            }
            var next = new UiSettings(Setting(DefaultSource.Text), Setting(DefaultOutput.Text), DefaultAll.IsChecked == true);
            next.Save();
            settings = next;
            State("设置已保存", "下次打开图包文件夹时使用新的默认设置。");
            if (selection == null && settings.Source.Length > 0) SetPath(settings.Source);
        }
        catch (Exception error) { ShowFailure(error, "设置未保存"); }
    }
}
