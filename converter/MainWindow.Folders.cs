using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private List<UiFolder> roots = [];
    private string[] folders = [];
    private OutputGroup[] outputGroups = [];
    private readonly HashSet<string> expandedKeys = new(Paths), separateKeys = new(Paths);
    private long chosenBytes;
    private string[] paths = [];
    private bool expansionPending;

    private void Browse(object sender, RoutedEventArgs e)
    {
        if (converting || dialog != null) return;
        pathChosen = true;
        var picker = new OpenFolderDialog { Title = "选择一个或多个图包文件夹", Multiselect = true };
        if (selection is { VirtualRoot: false }) picker.InitialDirectory = selection.Root;
        if (picker.ShowDialog(this) == true) SetPath(picker.FolderNames);
    }

    private void SetPath(params string[] entries)
    {
        if (converting || closing) return;
        updating = pathChosen = true;
        SourceFolder.Text = string.Join(" | ", entries);
        updating = false;
        _ = ScanAsync(true);
    }

    private void OnSourceChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || converting || updating || closing) return;
        pathChosen = true;
        _ = ScanAsync(false);
    }

    private void OnPathKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || converting) return;
        e.Handled = true;
        BrowseButton.Focus();
        _ = ScanAsync(true, preserve: true);
    }

    private void Rescan(object sender, RoutedEventArgs e)
    {
        if (!converting && dialog == null) _ = ScanAsync(true, preserve: true);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        bool accepts = !converting && dialog == null;
        e.Effects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        DragHalo.Visibility = Visible(accepts);
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => DragHalo.Visibility = Visibility.Collapsed;

    private async void OnDrop(object sender, DragEventArgs e)
    {
        OnDragLeave(sender, e);
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] entries || entries.Length == 0) return;
        e.Handled = true;
        if (converting || dialog != null) return;
        if (entries.All(Directory.Exists)) SetPath(entries);
        else if (active == null && entries.All(path => File.Exists(path) && path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)))
            await IncludePacks(entries);
        else await Ask("请选择文件夹或 BIN", "可一次拖入多个文件夹，也可单独拖入一组 BIN。");
    }

    private void ResetSource(bool preserve)
    {
        expandedKeys.Clear();
        separateKeys.Clear();
        if (preserve) RememberTree();
        selection = null;
        roots = [];
        folders = [];
        chosenBytes = 0;
        installed = [];
        extras.Clear();
        if (!preserve)
        {
            names.Clear();
            singleNames.Remove(JobMode.Append);
            mergeOrder.Clear();
            addedPacks.Clear();
            migrationFile = null;
        }
        ChildrenButton.Visibility = CompactPath.Visibility = Visibility.Collapsed;
        Hint.Visibility = Visible(string.IsNullOrWhiteSpace(SourceFolder.Text));
        DirectoryList.ContextMenu.DataContext = null;
        DirectoryList.ItemsSource = null;
        ClearPreview("选择文件夹后预览转换效果");
        State("");
        UpdateFolders();
        ListPacks();
    }

    private void RememberTree()
    {
        foreach (var node in roots.SelectMany(root => root.DescendantsAndSelf()))
        {
            if (node.Expanded) expandedKeys.Add(node.Key);
            if (node.Separate) separateKeys.Add(node.Key);
        }
    }

    // 选中 graphics 的子树时保留原始相对路径。其他不相干的目录交给扫描器组合，不枚举共同上级或整块盘。
    private static (Selection Scan, string[]? Preselected) ReadSource(string[] entries, CancellationToken token,
        IProgress<JobProgress> progress)
    {
        foreach (string entry in entries)
            if (!Directory.Exists(entry)) throw new DirectoryNotFoundException(entry);
        if (entries.Length == 1)
        {
            string name = Path.GetFileName(entries[0]);
            if (PackLayout.Current.IsOutput(name) || PackLayout.Legacy.IsOutput(name))
                return (Archive.Scan(Path.GetDirectoryName(entries[0])!, token, progress), null);
        }

        string? graphicsRoot = GraphicsFolder.FindRoot(entries[0]);
        if (graphicsRoot != null && entries.All(p => Paths.Equals(graphicsRoot, GraphicsFolder.FindRoot(p))) &&
            (entries.Length > 1 || (!Directory.Exists(PackLayout.Current.At(entries[0])) &&
                                    !Directory.Exists(PackLayout.Legacy.At(entries[0])))))
        {
            string[]? picked = entries.Any(p => Paths.Equals(p, graphicsRoot)) ? null :
                entries.Select(p => Path.GetRelativePath(graphicsRoot, p).Replace('\\', '/')).ToArray();
            return (Archive.Scan(graphicsRoot, token, progress), picked);
        }

        return (entries.Length == 1
            ? Archive.Scan(entries[0], token, progress)
            : Archive.ScanFolders(entries, token, progress), null);
    }

    private async Task ScanAsync(bool now, bool preserve = false)
    {
        preserve &= selection != null;
        string[]? previous = preserve ? folders : null;
        ++pathRevision;
        string? target = preserve ? AppendTarget?.FilePath : null;
        active?.Cancel();
        using var current = new CancellationTokenSource();
        active = current;
        ResetSource(preserve);
        var external = addedPacks.ToArray();
        try
        {
            if (string.IsNullOrWhiteSpace(SourceFolder.Text)) return;
            if (!now) await Task.Delay(275, current.Token);
            string[] entries = SourceFolder.Text.Split('|', StringSplitOptions.TrimEntries)
                .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim('"'))))
                .Distinct(Paths).ToArray();
            State("正在扫描", SourceFolder.Text, busy: true);
            var progress = Updates(current);
            var (source, chosen) = await Task.Run(() => ReadSource(entries, current.Token, progress));
            current.Token.ThrowIfCancellationRequested();
            // 读取大包的索引时玩家仍可修改输出位置，不能把旧路径和旧目录的清单写回窗口。
            string output;
            (PackInfo[] Installed, PackInfo[] Others) contents;
            int revision;
            do
            {
                revision = pathRevision;
                output = manualOutput || preserve ? OutputDirectory : DefaultDirectory(source);
                string directory = Path.IsPathFullyQualified(output) ? output : "";
                contents = await Task.Run(() => ReadPacks(source, directory, current.Token, external));
                current.Token.ThrowIfCancellationRequested();
            } while (revision != pathRevision);
            paths = entries;
            updating = true;
            OutputPath.Text = output;
            SourceFolder.Text = string.Join(" | ", entries);
            updating = false;
            installed = contents.Installed;
            extras.AddRange(contents.Others);
            BindSource(source, previous ?? chosen);
            if (!managing && source.Files.Count == 0 && (installed.Length > 0 || extras.Count > 0))
                SwitchMode(JobMode.Merge);
            else ListPacks(target);
            if (mode == JobMode.Append && AppendTarget != null && !Paths.Equals(target, AppendTarget.FilePath))
                UseTarget(AppendTarget);
            if (!managing) PreviewSelection();
            State("");
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            if (current == active) State("扫描已取消", "按 Enter 或 F5 重新扫描。");
        }
        catch (Exception error)
        {
            if (current == active) ShowFailure(error, "无法扫描");
        }
        finally { End(current); }
    }

    private string DefaultDirectory(Selection source)
    {
        if (!automaticOutput && settings.Output.Length != 0) return settings.Output;
        string? root = source.VirtualRoot ? null : GraphicsFolder.FindRoot(source.Root);
        return root != null ? PackLayout.Current.At(root) :
            graphics != null ? PackLayout.Current.At(graphics) : source.Destination;
    }

    private void BindSource(Selection source, string[]? chosen)
    {
        selection = source;
        SourceFolder.ToolTip = string.Join("\n", paths);
        RefreshPath();
        ChildrenButton.Visibility = Visible(source.Children.Length != 0);
        ChildrenButton.Content = $"下级图包 ({source.Children.Length:N0})";
        // 行内删除后的重扫也会直接绑定新来源，不经过 ResetSource。
        RememberTree();
        roots = UiFolder.Tree(source.Groups);
        if (chosen == null)
        {
            if (settings.SelectAll || paths.Length > 1)
                foreach (var node in roots) node.Choose(true);
        }
        else
        {
            var choices = chosen.ToHashSet(Paths);
            foreach (var folder in roots.SelectMany(node => node.DescendantsAndSelf()))
            {
                // 子目录移走后，原来的“仅本层图片”会并回目录行。
                if (folder.Checked != true && (choices.Contains(folder.Key) ||
                    folder.Children.Count == 0 && choices.Contains(folder.Key + "/."))) folder.Choose(true);
                folder.Expanded = expandedKeys.Contains(folder.Key);
                folder.Separate = separateKeys.Contains(folder.Key);
            }
        }
        expandedKeys.Clear();
        separateKeys.Clear();
        DirectoryList.ItemsSource = roots;
        UpdateFolders();
    }

    private void SelectFolders(object sender, RoutedEventArgs e)
    {
        bool value = UiFolder.Aggregate(roots) != true;
        foreach (var node in roots) node.Choose(value);
        ChangedFolders();
    }

    private void SelectFolder(object sender, RoutedEventArgs e)
    {
        var node = (UiFolder)((CheckBox)sender).DataContext;
        node.Choose(node.Checked != true);
        ChangedFolders(node.Checked == true ? node.Key : null);
    }

    private void TreeKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.OriginalSource is not TreeViewItem { DataContext: UiFolder { Enabled: true } node }) return;
        node.Choose(node.Checked != true);
        ChangedFolders(node.Checked == true ? node.Key : null);
        e.Handled = true;
    }

    private void PreviewFolder(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is UiFolder { Enabled: true } node) PreviewSelection(node.Key);
    }

    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.Tag = SourceDirectory((UiFolder)button.DataContext);
        Open(sender, e);
    }

    private string SourceDirectory(UiFolder node) =>
        Path.GetFullPath(FolderPath(selection!, JobFolders.DirectoryOf(node.Key)));

    private async void DeleteFolder(object sender, RoutedEventArgs e) =>
        await DeleteScope([((UiFolder)((Button)sender).DataContext).Key]);

    private void ToggleSeparate(object sender, RoutedEventArgs e)
    {
        var node = (UiFolder)((CheckBox)sender).DataContext;
        node.Separate = !node.Separate;
        UpdateGroups();
    }

    private void ToggleChildren(object sender, RoutedEventArgs e)
    {
        var node = (UiFolder)((CheckBox)sender).DataContext;
        node.SplitChildren(node.ChildrenSeparate != true);
        UpdateGroups();
    }

    private void UpdateGroups()
    {
        State("");
        outputGroups = UiFolder.OutputGroups(roots);
        OutputFields();
    }

    private void UpdateFolderTargets(Func<string, string> fileName)
    {
        foreach (var node in roots.SelectMany(root => root.DescendantsAndSelf()))
            node.DisplayTarget(mode == JobMode.Separate, fileName);
    }

    private void FolderMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // 右键不一定改变 TreeView 的当前选中行，菜单始终操作实际触发它的目录。
        if (selection == null || e.OriginalSource is not FrameworkElement { DataContext: UiFolder node })
        {
            e.Handled = true;
            return;
        }
        DirectoryList.ContextMenu.DataContext = node;
        OnlyFolder.IsEnabled = node.Enabled;
        SplitChildren.IsEnabled = node.CanSplit && mode is JobMode.Separate or JobMode.New;
        DeselectFolder.IsEnabled = node.Checked != false;
        OpenSourceFolder.Tag = SourceDirectory(node);
    }

    private void ChooseOnlyFolder(object sender, RoutedEventArgs e)
    {
        var node = (UiFolder)((FrameworkElement)sender).DataContext;
        node.ChooseOnly(roots);
        ChangedFolders(node.Key);
        if (mode == JobMode.New)
            State("仅选择了当前目录", "分次转换时，请为每份 BIN 使用不同的文件名，或改用“按目录分包”。");
    }

    private void ChooseChildren(object sender, RoutedEventArgs e) => SplitFolder((UiFolder)((MenuItem)sender).DataContext);

    private void SplitFolder(UiFolder node)
    {
        node.SplitChildren(true);
        node.Expanded = true;
        if (mode == JobMode.New)
        {
            UpdateFolders();
            SwitchMode(JobMode.Separate);
        }
        else UpdateGroups();
    }

    private void UncheckFolder(object sender, RoutedEventArgs e)
    {
        var node = (UiFolder)((MenuItem)sender).DataContext;
        node.Choose(false);
        ChangedFolders();
    }

    private void ExpandFolders(object sender, RoutedEventArgs e)
    {
        var parents = roots.SelectMany(node => node.DescendantsAndSelf()).Where(node => node.Children.Count > 0).ToArray();
        bool expand = parents.Any(node => !node.Expanded);
        foreach (var folder in parents) folder.Expanded = expand;
    }

    private void ExpansionChanged(object sender, RoutedEventArgs e)
    {
        // 展开全部会触发多个子节点事件，等本轮布局完成再汇总一次。
        if (expansionPending) return;
        expansionPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            expansionPending = false;
            RefreshExpansion();
        });
    }

    private void RefreshExpansion() =>
        ExpandButton.Content = roots.SelectMany(node => node.DescendantsAndSelf()).Any(node => node.Children.Count > 0 && !node.Expanded)
            ? "展开全部" : "折叠全部";

    private void UpdateFolders()
    {
        var chosen = roots.SelectMany(node => node.Selected()).ToArray();
        folders = chosen.Select(node => node.Key).ToArray();
        outputGroups = UiFolder.OutputGroups(roots);
        chosenBytes = chosen.Sum(node => node.Bytes);
        SelectAll.IsChecked = UiFolder.Aggregate(roots);
        SelectAll.IsEnabled = selection?.Files.Count > 0;
        CountValue.Text = selection == null ? "" : $"已选 {chosen.Sum(node => node.Count):N0} 张";
        FooterTotal.Text = selection == null ? "未选择图片" : $"{CountValue.Text} · {Size(chosenBytes)}";
        RefreshEstimate();
        ExpandButton.Visibility = Visible(roots.Any(node => node.Children.Count > 0));
        RefreshExpansion();
        FolderHint.Visibility = Visible(roots.Count == 0);
        FolderHint.Text = selection == null ? "支持 PNG、JPEG 和静态 WebP。转换前请退出 FM27。" : "没有找到 PNG、JPEG 或静态 WebP 图片。";
    }

    private void ChangedFolders(string? preferred = null)
    {
        State("");
        UpdateFolders();
        OutputFields();
        PreviewSelection(preferred);
    }

    private void ShowChildren(object sender, RoutedEventArgs e)
    {
        if (selection == null) return;
        var menu = new ContextMenu { PlacementTarget = ChildrenButton };
        foreach (var child in selection.Children)
        {
            var item = new MenuItem { Header = new TextBlock { Text = child }, Tag = FolderPath(selection, child) };
            item.Click += (_, _) => SetPath((string)item.Tag);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private static string FolderPath(Selection source, string folder)
    {
        if (source.Roots == null) return Path.Combine(source.Root, folder);
        var (directory, relative) = TextureMappings.ResolveRoot(source.Roots, folder + "/") ??
            throw new MissingOriginalException(folder);
        return relative.Length == 0 ? directory : directory + "/" + relative.TrimEnd('/');
    }
}
