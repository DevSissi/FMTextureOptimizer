using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow : Window
{
    private CancellationTokenSource? active;
    private Selection? selection, filtered;
    private string? alternative;
    private bool pathChosen, converting, closing, restoreRunning;
    private string notes = "";
    private TaskCompletionSource<bool>? dialog;
    private IInputElement? previousFocus;
    private readonly HashSet<string> chosen = new(StringComparer.OrdinalIgnoreCase);

    // 使用“.”区分根目录文件与恰好也叫“本层图片”的实际文件夹。
    private record Option(string Key, string Title, string Hint, bool Initial, bool Enabled, Action<Option> Changed)
    {
        public string Id => "Group." + Key;
        public bool Checked
        {
            get;
            set
            {
                if (field == value || !Enabled) return;
                field = value;
                Changed(this);
            }
        } = Initial;
    }

    public MainWindow()
    {
        InitializeComponent();
        PrepareWindow();
        Loaded += Ready;
    }

    private async void Ready(object sender, RoutedEventArgs e)
    {
        Loaded -= Ready;
        var path = await Task.Run(GraphicsFolder.Detect);
        if (pathChosen || closing || !IsLoaded) return;
        if (path != null) SetPath(path);
        else SourceFolder.Focus();
    }

    private static string Size(long count)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = count;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private void Browse(object sender, RoutedEventArgs e)
    {
        if (converting || dialog != null) return;
        pathChosen = true;
        var picker = new OpenFolderDialog { Title = "选择图像文件夹", Multiselect = false };
        if (selection != null) picker.InitialDirectory = selection.Root;
        if (picker.ShowDialog(this) == true) SetPath(picker.FolderName);
    }

    private void SetPath(string path)
    {
        if (SourceFolder.Text == path) _ = ScanAsync(true);
        else SourceFolder.Text = path;
    }

    private void SwitchScope(object sender, RoutedEventArgs e)
    {
        if (!converting && alternative != null) SetPath(alternative);
    }

    private void OnPathKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || converting) return;
        e.Handled = true;
        BrowseButton.Focus();
        _ = ScanAsync(true);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        bool accepts = !converting && dialog == null;
        e.Effects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        DragHalo.Visibility = accepts ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => DragHalo.Visibility = Visibility.Collapsed;

    private void OnDrop(object sender, DragEventArgs e)
    {
        OnDragLeave(sender, e);
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        if (converting || dialog != null) return;
        if (paths.Length == 1 && Directory.Exists(paths[0])) SetPath(paths[0]);
        else _ = Ask("请选择一个文件夹", "一次拖入一个文件夹，再选择其中需要转换的子目录。");
    }

    private void OnSourceChanged(object sender, RoutedEventArgs e)
    {
        if (IsInitialized && !converting)
        {
            pathChosen = true;
            _ = ScanAsync(false);
        }
    }

    private void State(string label, string result, string count = "", double? percent = null,
                       bool busy = false, bool error = false, string details = "")
    {
        StatusText.Text = label;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "Alert" : "Ink");
        ResultText.Text = result;
        ScanNote.Text = result;
        ScanNote.Visibility = Summary.Visibility == Visibility.Collapsed && result.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultText.ToolTip = result;
        ResultText.TextWrapping = busy ? TextWrapping.NoWrap : TextWrapping.Wrap;
        ResultText.TextTrimming = TextTrimming.CharacterEllipsis;
        ProgressText.Text = count;
        notes = details;
        DetailsButton.Visibility = details.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusRow.Visibility = label.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        WorkProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        WorkProgress.IsIndeterminate = busy && percent == null;
        WorkProgress.Value = percent ?? 0;
    }

    private void ShowFailure(Exception error, string? title = null)
    {
        if (error is AggregateException aggregate) error = aggregate.Flatten().InnerExceptions[0];
        string info = error switch
        {
            PackConflictException => "当前目录同时有新旧两份纹理包。请将其中一份移出图包目录后再试。",
            ForeignPackException => "同名目录不是可替换的纹理包，已保留所有文件。",
            MissingOriginalException => "缺少原图或 XML，无法安全回退。已保留当前纹理包，请查看处理明细。",
            DirectoryNotFoundException => "找不到这个文件夹，请检查路径。",
            UnauthorizedAccessException => "无法访问文件夹或其中的文件，请检查是否可读写。",
            DllNotFoundException or BadImageFormatException => "运行库加载失败，请重新完整解压 Windows x64 发行包。",
            IOException e when (e.HResult & 0xffff) is 39 or 112 => "磁盘空间不足，请腾出空间后重试。",
            IOException => "文件读写失败，请检查目录或退出游戏后重试。",
            _ => "请检查详细信息后重试。"
        };
        if (error is MissingOriginalException && selection != null)
            selection = selection with { OriginalsMissing = true };
        State(title ?? (restoreRunning ? "未恢复原版" : converting ? "转换未完成" : "无法扫描"),
              info, error: true, details: error.Message);
    }

    private IProgress<JobProgress> Updates(CancellationTokenSource current) =>
        new Progress<JobProgress>(msg =>
        {
            if (current != active || current.IsCancellationRequested) return;
            var text = msg.Phase switch
            {
                Phase.Scanning => "扫描图像",
                Phase.PriorPack => "核对已有纹理包",
                Phase.Encoding => "转换图像",
                Phase.Mapping => "整理映射",
                Phase.Verifying => "校验新纹理包",
                Phase.Restoring => "核对原图",
                Phase.CheckingOriginals => "校验纹理包",
                Phase.DeletingOriginals => "正在删除原图",
                _ => "保存纹理包"
            };
            string counter = msg.Total == 0 ? $"{msg.Current:N0} 张" : $"{msg.Current:N0} / {msg.Total:N0}";
            if (msg.Skipped > 0) counter += $"  ·  跳过 {msg.Skipped:N0}";
            State(text, msg.Path.Length == 0 ? "正在处理…" : msg.Path, counter,
                  msg.Total == 0 ? null : 100.0 * msg.Current / msg.Total, busy: true);
        });

    private void Buttons(bool running, bool complete = false)
    {
        bool library = selection?.Gallery != null;
        bool showOpen = complete || library;
        bool available = selection?.State == PackState.Available;
        CancelButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = running;
        ConvertButton.Visibility = running || showOpen ? Visibility.Collapsed : Visibility.Visible;
        ConvertButton.IsEnabled = !running && !showOpen && selection?.State is PackState.Available or PackState.Absent &&
                                  filtered?.Files.Count > 0;
        ConvertLabel.Text = available ? "重新转换" : "开始转换";
        SelectAll.IsEnabled = !running && !library && selection?.Files.Count > 0 && selection.State != PackState.Protected;
        DirectoryList.IsEnabled = !running;
        OpenButton.Visibility = !running && showOpen ? Visibility.Visible : Visibility.Collapsed;
        OpenButton.Content = library ? "打开图库目录" : "打开输出目录";
        RestoreButton.Visibility = !running && (available || library) ? Visibility.Visible : Visibility.Collapsed;
        RestoreButton.IsEnabled = selection?.CanRestore == true;
        RestoreButton.ToolTip = RestoreButton.IsEnabled ? "移除当前目录的纹理包，保留所有原件" : "请先补回缺少的原图和 XML，再重新扫描";
        DeleteOriginalsButton.Visibility = !running && available && selection?.Portable == true &&
            filtered?.Files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ChildrenButton.IsEnabled = !running;
    }

    private void Reset()
    {
        selection = filtered = null;
        alternative = null;
        chosen.Clear();
        ScopeLink.Visibility = ChildrenButton.Visibility = Visibility.Collapsed;
        DirectoryList.ItemsSource = null;
        Choices.Visibility = Visibility.Collapsed;
        Summary.Visibility = Visibility.Collapsed;
        SelectAll.IsChecked = true;
        Hint.Visibility = string.IsNullOrWhiteSpace(SourceFolder.Text) ? Visibility.Visible : Visibility.Collapsed;
        CompactPath.Visibility = Visibility.Collapsed;
        SourceFolder.ToolTip = OutputPath.ToolTip = null;
        CountValue.Text = SizeValue.Text = OutputPath.Text = "—";
        CountLabel.Text = "图片数量";
        SizeLabel.Text = "原图大小";
        Instruction.Text = "支持 PNG、JPEG 和静态 WebP。转换前请退出 FM27。";
        State("", "");
        ClearPreview("选定文件夹后预览转换效果");
        Buttons(false);
    }

    private void FillGroups()
    {
        if (selection == null || selection.Gallery != null)
        {
            DirectoryList.ItemsSource = null;
            Choices.Visibility = Visibility.Collapsed;
            return;
        }
        bool all = SelectAll.IsChecked == true;
        bool allowed = selection.State is PackState.Absent or PackState.Available;
        bool duplicate = selection.Groups.Any(g => g.Key == "本层图片");
        DirectoryList.ItemsSource = selection.Groups.Select(g =>
        {
            string title = duplicate && g.Key == "." ? "当前目录的图片" : g.Title;
            return new Option(g.Key, title, $"{title} · {g.Count:N0} 张 · {Size(g.Bytes)}",
                g.Count > 0 && (all || chosen.Contains(g.Key)), allowed && !all && g.Count > 0, GroupChanged);
        }).ToArray();
        Choices.Visibility = selection.Groups.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowSummary(Selection input)
    {
        Summary.Visibility = input.Files.Count > 0 || input.Gallery != null ? Visibility.Visible : Visibility.Collapsed;
        OutputPath.ToolTip = input.Gallery == null ? input.Destination : input.ActiveDirectory;
        SourceFolder.ToolTip = input.Root;
        RefreshPath();
        ChildrenButton.Visibility = input.Children.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (input.Children.Length > 0)
        {
            ChildrenButton.Content = $"有 {input.Children.Length:N0} 个下级目录含独立纹理包   ›";
        }
        FillGroups();
        ApplyChoice();
    }

    private void ApplyChoice(string? selected = null, string? previewPath = null)
    {
        if (selection == null) return;
        filtered = selection.Filter(SelectAll.IsChecked == true ? null : chosen);
        Buttons(false);
        if (selection.Gallery is Library library)
        {
            Instruction.Text = "未找到完整原图。当前可预览纹理包，无法恢复原版。";
            CountLabel.Text = "已打包";
            SizeLabel.Text = "图库大小";
            CountValue.Text = $"{library.Entries.Count:N0} 张";
            SizeValue.Text = Size(library.Size);
            State("", "");
            _ = ShowPhoto();
            return;
        }
        CountLabel.Text = SelectAll.IsChecked == true ? "图片数量" : "已选图片";
        if (selection.ArchivedGroups.Count > 0)
            Instruction.Text = $"自动保留 {string.Join("、", selection.ArchivedGroups)} 中已打包的图片。缺少原图，暂时无法恢复原版。";
        else if (selection.OriginalsMissing)
            Instruction.Text = "缺少部分原图或 XML。补回原件并重新扫描后，才能恢复原版。";
        CountValue.Text = $"{filtered.Files.Count:N0} 张";
        SizeValue.Text = Size(filtered.SourceSize);
        if (selection.State == PackState.Protected)
        {
            State("保留同名目录", "含有无法识别的文件，请另选文件夹。");
            ClearPreview("此目录受保护");
            return;
        }
        if (selection.Files.Count == 0)
        {
            State("", "未找到 PNG、JPEG 或 WebP 图片，请检查路径。");
            ClearPreview("暂无可预览的图片");
            return;
        }
        if (filtered.Files.Count == 0)
        {
            State("", "勾选上方目录，或打开全选。");
            ClearPreview("尚未选择图片");
            return;
        }
        State("", selection.OriginalsMissing && selection.ArchivedGroups.Count == 0 ? "已保留现有纹理包。" :
            selection.Installed == PackLayout.Legacy ? "重新转换将升级本目录的旧版纹理包。" :
            selection.State == PackState.Available ? "校验通过后替换本目录的整份纹理包。" : "");
        int start = previewPath != null ? filtered.Files.FindIndex(f => f.Path == previewPath)
            : selected == null ? 0 : filtered.Files.FindIndex(f => f.Group == selected);
        _ = ShowPhoto(Math.Max(0, start));
    }

    private void SelectionModeChanged(object sender, RoutedEventArgs e)
    {
        if (selection == null) return;
        FillGroups();
        ApplyChoice();
    }

    private void GroupChanged(Option option)
    {
        if (option.Checked) chosen.Add(option.Key);
        else chosen.Remove(option.Key);
        ApplyChoice(option.Checked ? option.Key : null);
    }

    private async Task ScanAsync(bool now)
    {
        active?.Cancel();
        using var current = new CancellationTokenSource();
        active = current;
        Reset();
        string path = SourceFolder.Text.Trim().Trim('"');
        try
        {
            if (path.Length == 0) return;
            if (!now) await Task.Delay(260, current.Token);
            path = Path.GetFullPath(path);
            Buttons(true);
            State("正在扫描", path, busy: true);
            var other = await Task.Run(() => GraphicsFolder.Alternative(path));
            current.Token.ThrowIfCancellationRequested();
            if (other != null)
            {
                alternative = other;
                ScopeLink.Content = Path.GetFileName(other).Equals("faces", StringComparison.OrdinalIgnoreCase)
                    ? "仅头像" : "全部图像";
                ScopeLink.ToolTip = other;
                ScopeLink.Visibility = Visibility.Visible;
            }
            var updates = Updates(current);
            var result = await Task.Run(() => Archive.Scan(path, current.Token, updates));
            current.Token.ThrowIfCancellationRequested();
            selection = result;
            ShowSummary(result);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            if (current == active) State("扫描已取消", "重新选择文件夹或按 Enter 键再次扫描。");
        }
        catch (Exception error)
        {
            if (current == active) ShowFailure(error);
        }
        finally { End(current); }
    }

    private async void Start(object sender, RoutedEventArgs e)
    {
        if (active != null || selection == null || !ConvertButton.IsEnabled || dialog != null) return;
        if (Program.GameRunning() &&
            !await Ask("FM27 正在运行", "建议先退出游戏，避免文件占用。", "仍要继续")) return;
        if (selection.State == PackState.Available && (SelectAll.IsChecked != true || selection.Installed == PackLayout.Legacy) &&
            !await Ask(selection.Installed == PackLayout.Legacy ? "升级当前目录的旧版纹理包？" : "替换当前目录的整份纹理包？",
                "新纹理包包含这次勾选的图片。已无原图的整组会保留。校验通过后只替换下面这份纹理包，原图和 XML 保持不变。",
                "继续转换", selection.ActiveDirectory)) return;
        using var current = Begin(false);
        var timer = Stopwatch.StartNew();
        var updates = Updates(current);
        string source = selection.Root;
        var installed = selection.Installed;
        var groups = SelectAll.IsChecked == true ? null : new HashSet<string>(chosen, StringComparer.OrdinalIgnoreCase);
        bool AcceptPartial(List<Issue> issues) => Dispatcher.InvokeAsync(() =>
            Ask($"有 {issues.Count:N0} 张图片无法转换", $"新纹理包会跳过这些图片，包括 {issues[0].Path}。取消将保留原纹理包。",
                "仍然替换")).Task.Unwrap().GetAwaiter().GetResult();
        bool complete = false;
        try
        {
            var (scanned, result) = await Task.Run(() =>
            {
                var latest = Archive.Scan(source, current.Token, updates);
                if (installed != latest.Installed) throw new ForeignPackException(source);
                return (latest, Archive.Convert(latest.Filter(groups), current.Token, updates, AcceptPartial));
            });
            if (result.Published)
            {
                complete = true;
                selection = scanned with { State = PackState.Available, Installed = PackLayout.Current,
                    Portable = true, OriginalsMissing = scanned.ArchivedGroups.Count > 0 };
                FillGroups();
                ApplyChoice(previewPath: pair?.Path);
                string message = $"纹理包大小 {Size(result.OutputBytes)}，用时 {timer.Elapsed.TotalSeconds:0.0} 秒。重启 FM27 后生效。";
                if (result.Preserved > 0) message = $"已保留 {result.Preserved:N0} 张旧图。" + message;
                State("转换完成", message, $"成功 {result.Converted:N0} · 跳过 {result.Skipped.Count:N0}", details: Describe(result));
                Reveal(StatusText);
            }
            else State("未生成新纹理包", result.Converted == 0 ? "没有可转换的图片，原文件保持不变。" : "原纹理包已保留。",
                       details: Describe(result));
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            State("转换已取消", "未替换已有纹理包，原图保持不变。");
        }
        catch (Exception error) { ShowFailure(error); }
        finally { End(current, complete); }
    }

    private async void RestorePack(object sender, RoutedEventArgs e)
    {
        if (active != null || selection?.CanRestore != true || dialog != null) return;
        string children = selection.Children.Length == 0 ? "" : $"\n另有 {selection.Children.Length} 份子目录纹理包，仍会独立生效。";
        if (!await Ask("恢复当前文件夹的原版图像？",
            "退出 FM27 后继续。将移除下面这份完整纹理包，保留所有原图、XML 和子目录纹理包。勾选范围不影响恢复。" +
            children, "恢复原版", selection.ActiveDirectory)) return;
        using var current = Begin(true);
        var updates = Updates(current);
        string root = selection.Root;
        try
        {
            var result = await Task.Run(() => Archive.Restore(root, current.Token, updates, selection.Installed));
            selection = selection with { State = PackState.Absent, Installed = null, Portable = false };
            State("已恢复原版", $"已移除含 {result.Count:N0} 张图片的纹理包，原图和 XML 未改动。" + children,
                details: result.RetainedPack == null ? "" : "旧纹理包仍占用空间：" + result.RetainedPack);
            Reveal(StatusText);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            State("恢复已取消", "纹理包和原图都未改变。");
        }
        catch (Exception error) { ShowFailure(error); }
        finally { End(current); }
    }

    private async void DeleteOriginals(object sender, RoutedEventArgs e)
    {
        if (active != null || dialog != null || filtered is not { State: PackState.Available, Portable: true } input ||
            input.Files.Count == 0) return;
        if (Program.GameRunning())
        {
            await Ask("请先退出 FM27", "游戏正在运行，原图保持不变。");
            return;
        }

        bool showOpen = OpenButton.Visibility == Visibility.Visible;
        using var current = Begin(false);
        using var originals = new OriginalImages();
        var progress = Updates(current);
        try
        {
            State("校验纹理包", "正在核对勾选范围内的原图，尚未删除任何文件。", busy: true);
            await Task.Run(() => originals.Prepare(input, current.Token, progress));
            current.Token.ThrowIfCancellationRequested();
            if (originals.Count == 0)
            {
                State("没有可删除的原图", "仅可删除已成功转换且未改动的原图。已跳过链接和下级独立图包。");
                return;
            }

            var details = input.Root + "\n\n" + string.Join("\n", originals.Groups);
            int other = input.Files.Count - originals.Count;
            if (other > 0) details += $"\n另有 {other:N0} 张图片不在删除范围内。";
            if (!await Ask($"永久删除 {originals.Count:N0} 张原图？",
                    $"删除后无法使用“恢复原版”，也无法从纹理包还原原图。\n这些原图共 {Size(originals.Bytes)}，不会进入回收站。\n\n" +
                    "XML 和纹理包会保留。依赖原图的插件或皮肤可能无法显示图片。",
                    "永久删除原图", details, destructive: true))
            {
                State("已取消删除", "原图、XML 和纹理包均未改动。");
                return;
            }
            current.Token.ThrowIfCancellationRequested();
            if (Program.GameRunning())
            {
                State("未删除原图", "请先退出 FM27。");
                return;
            }

            CancelButton.Content = "停止";
            State("正在删除原图", "停止后，已经删除的原图无法恢复。", busy: true);
            var skipped = await Task.Run(() => originals.DeleteConfirmed(input.Root, current.Token, progress));
            if (closing) return;
            showOpen = false;
            var latest = await Task.Run(() => Archive.Scan(input.Root, CancellationToken.None));
            chosen.IntersectWith(latest.Groups.Select(group => group.Key));
            selection = latest;
            ShowSummary(latest);
            string message = $"已删除 {originals.Deleted:N0} 张原图，保留 XML 和纹理包。";
            if (originals.Deleted > 0) message += "无法恢复原版。";
            if (skipped.Count > 0) message += $"已跳过 {skipped.Count:N0} 张已改动或无法删除的图片。";
            State(current.IsCancellationRequested ? "已停止删除" : "删除完成", message,
                details: string.Join("\n", skipped));
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            State("已取消删除", "未删除任何文件。");
        }
        catch (Exception error)
        {
            if (originals.Deleted == 0) ShowFailure(error, "未删除原图");
            else
            {
                selection = input with { OriginalsMissing = true };
                State("删除已停止", $"已删除 {originals.Deleted:N0} 张原图，无法恢复原版。请重新扫描。",
                    error: true, details: error.Message);
            }
        }
        finally
        {
            CancelButton.Content = "取消";
            End(current, showOpen);
        }
    }

    private CancellationTokenSource Begin(bool restoring)
    {
        var current = new CancellationTokenSource();
        active = current;
        converting = true;
        restoreRunning = restoring;
        ScopeLink.IsEnabled = SourceFolder.IsEnabled = BrowseButton.IsEnabled = false;
        Buttons(true);
        State(restoring ? "正在核对原图" : "正在准备转换", selection!.Root, busy: true);
        return current;
    }

    private static string Describe(Outcome outcome)
    {
        var details = new StringBuilder();
        if (outcome.RetainedPack != null) details.AppendLine($"原纹理包仍占用空间：{outcome.RetainedPack}");
        foreach (var issue in outcome.Skipped)
        {
            string reason = issue.Error switch
            {
                "UnauthorizedAccessException" => "没有读取权限",
                "FileNotFoundException" or "DirectoryNotFoundException" => "文件已移动或删除",
                string e when e.StartsWith("WebP decoder unavailable", StringComparison.Ordinal) => "缺少 WebP 所需的 Visual C++ x64 运行库",
                "Animated WebP is not supported." => "不支持动态 WebP",
                _ => "无法解码图片或数据校验失败"
            };
            details.AppendLine($"{issue.Path}  ·  {reason}");
        }
        foreach (string path in outcome.Normalized) details.AppendLine($"{path}  ·  已在内存中兼容处理，原图未修改");
        return details.ToString().TrimEnd();
    }

    private void ShowChildren(object sender, RoutedEventArgs e)
    {
        if (selection == null) return;
        var menu = new ContextMenu { PlacementTarget = ChildrenButton };
        foreach (var child in selection.Children)
        {
            var item = new MenuItem { Header = new TextBlock { Text = child }, Tag = Path.Combine(selection.Root, child) };
            item.Click += (_, _) => SetPath((string)item.Tag);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void ShowDetails(object sender, RoutedEventArgs e) => _ = Ask("处理明细", "", null, notes);

    private async Task<bool> Ask(string heading, string body, string? action = null, string details = "", bool destructive = false)
    {
        if (dialog != null || closing) return false;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog = pending;
        previousFocus = Keyboard.FocusedElement;
        Body.IsEnabled = Footer.IsEnabled = StatusPanel.IsEnabled = false;
        DialogTitle.Text = heading;
        DialogBody.Text = body;
        DialogBody.Visibility = body.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DialogReject.Visibility = action == null ? Visibility.Collapsed : Visibility.Visible;
        DialogAccept.Content = action ?? "关闭";
        DialogAccept.SetResourceReference(Control.BackgroundProperty, destructive ? "Alert" : "Accent");
        Details.Text = details;
        Details.Visibility = details.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Reveal(DialogOverlay);
        (action == null ? DialogAccept : DialogReject).Focus();
        bool result = await pending.Task;
        DialogOverlay.Visibility = Visibility.Collapsed;
        Body.IsEnabled = Footer.IsEnabled = StatusPanel.IsEnabled = true;
        dialog = null;
        if (previousFocus != null) Keyboard.Focus(previousFocus);
        return result;
    }

    private void Accept(object sender, RoutedEventArgs e) => dialog?.TrySetResult(true);
    private void Reject(object sender, RoutedEventArgs e) => dialog?.TrySetResult(false);
    private void Cancel(object sender, RoutedEventArgs e) => Stop();
    private void Exit(object sender, RoutedEventArgs e) => Close();

    private void Stop()
    {
        active?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "正在取消…";
    }

    private void End(CancellationTokenSource current, bool complete = false)
    {
        if (current != active) return;
        active = null;
        converting = restoreRunning = false;
        ScopeLink.IsEnabled = SourceFolder.IsEnabled = BrowseButton.IsEnabled = true;
        Buttons(false, complete);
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

    private void Open(object sender, RoutedEventArgs e)
    {
        if (selection != null && Directory.Exists(selection.ActiveDirectory))
            Process.Start(new ProcessStartInfo(selection.ActiveDirectory) { UseShellExecute = true });
    }
}
