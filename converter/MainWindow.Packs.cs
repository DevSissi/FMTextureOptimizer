using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private sealed class PackRow(PackInfo pack, bool external) : INotifyPropertyChanged
    {
        internal PackInfo Pack => pack;
        public string Name => pack.Legacy ? Path.GetFileName(pack.Directory) : pack.Name;
        public string Hint => !Valid ? pack.FilePath + "\n" + pack.Error :
            pack.FilePath + "\n" + Format + (Advice.Length == 0 ? "" : "\n" + Advice) +
            (external ? "\n外部图包不在恢复原版的范围内。" : "");
        // BIN 记录的是格式代号，不能据此推断创建它的转换器补丁版本。
        private readonly (string Version, string Hint, string Advice) format = pack switch
        {
            { Valid: false } => ("", "", ""),
            { Legacy: true } => ("1.x", "可迁移", "点“迁移”另存为 2.1 单文件 BIN，原包保留。早期图包需保留原图和 XML。"),
            { BinVersion: 2 } => ("2.0", "可升级", "可直接使用。追加或合并时，输出会升级为 2.1 格式，已有纹理保留原编码。"),
            { BinVersion: 3 } => ("2.1", "", ""),
            _ => throw new InvalidDataException("Unknown BIN format.")
        };
        public string Format => Valid ? $"{format.Version} 格式 · {pack.SingleCodec?.DisplayName() ?? "混合编码"}" : "";
        public string UpdateHint => format.Hint;
        public string Advice => format.Advice;
        public bool Legacy => pack.Legacy;
        public bool Valid => pack.Valid;
        public bool Active => Valid && pack.Enabled && !external;
        public string Status => !Valid ? "无法读取" : external ? pack.Enabled ? "外部图包" : "外部 · 停用" :
            pack.Enabled ? "已启用" : "已停用";
        public string Toggle => pack.Enabled ? "停用" : "启用";
        public string Quantity => Valid ? $"{pack.Count:N0}" : "—";
        public string Size => Valid ? MainWindow.Size(pack.Bytes) : "—";
        public bool CanMerge => Valid && !Legacy;
        public bool Included => Priority > 0;
        public int Priority { get; private set; }
        public bool CanMoveUp => Priority > 1;
        public bool CanMoveDown { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void SetPriority(int priority, int total)
        {
            bool canMoveDown = priority > 0 && priority < total;
            if (Priority == priority && CanMoveDown == canMoveDown) return;
            Priority = priority;
            CanMoveDown = canMoveDown;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }

    private bool managing;
    private PackInfo[] installed = [];
    private readonly List<PackInfo> extras = [];
    private readonly ObservableCollection<PackRow> rows = [];
    private readonly HashSet<string> addedPacks = new(Paths);
    private readonly List<string> mergeOrder = [];
    private string? migrationFile, lastRemovedFolder;
    private PackInfo? MigrationTarget => rows.FirstOrDefault(row =>
        row.Valid && row.Legacy && Paths.Equals(row.Pack.FilePath, migrationFile))?.Pack;
    private PackInfo? CurrentPack => (PackList.SelectedItem as PackRow)?.Pack;
    private PackInfo? AppendTarget => (AppendBox.SelectedItem as PackRow)?.Pack;
    private bool UsesFolders => mode is JobMode.Separate or JobMode.New or JobMode.Append;

    private static (PackInfo[] Installed, PackInfo[] Others) ReadPacks(Selection? input, string output,
        CancellationToken token, string[]? external = null)
    {
        PackInfo[] local = input is { VirtualRoot: false } ? PackManagement.Installed(input.Root, token) : [];
        output = Path.TrimEndingDirectorySeparator(output);
        PackInfo[] others = output.Length == 0 || input != null && !input.VirtualRoot &&
            (Paths.Equals(output, input.Destination) || Paths.Equals(output, PackLayout.Legacy.At(input.Root)))
            ? [] : PackManagement.List(output, token);
        if (external == null || external.Length == 0) return (local, others);
        var known = local.Concat(others).Select(p => p.FilePath).ToHashSet(Paths);
        var added = external.Where(path => !known.Contains(path) && Path.Exists(path))
            .Select(path => PackManagement.Inspect(path, token));
        return (local, others.Concat(added).ToArray());
    }

    private async Task ReloadPacks(string? selected = null)
    {
        string output = OutputDirectory;
        var input = selection;
        var external = addedPacks.ToArray();
        var contents = await Task.Run(() => ReadPacks(input, output, CancellationToken.None, external));
        installed = contents.Installed;
        extras.Clear();
        extras.AddRange(contents.Others);
        ListPacks(selected);
    }

    // 已提交的磁盘操作与列表刷新分开报告，防止刷新失败后用户再次执行同一操作。
    private async Task Completed(string title, string message, string count = "", string details = "", string? selected = null)
    {
        CancelButton.IsEnabled = false;
        State(title, "正在刷新图包列表…", busy: true);
        try { await ReloadPacks(selected); }
        catch (Exception error)
        {
            if (JobStatus.Cause(error) is OutOfMemoryException) message += " 读取列表时内存不足。";
            message += " 图包列表未能刷新，请按 F5 重新扫描。";
            details = (details + "\n" + error.Message).Trim();
        }
        State(title, message, count, details: details);
    }

    private void ListPacks(string? selected = null, string[]? include = null)
    {
        updating = true;
        string? pick = selected ?? CurrentPack?.FilePath;
        string? target = mode == JobMode.Append && selected != null ? selected : AppendTarget?.FilePath;
        PackList.ItemsSource = rows;
        rows.Clear();
        var local = installed.Select(pack => pack.FilePath).ToHashSet(Paths);
        foreach (var pack in installed) rows.Add(new(pack, false));
        foreach (var pack in extras)
            if (!local.Contains(pack.FilePath)) rows.Add(new(pack, true));
        var candidates = rows.Where(row => row.CanMerge && row.Pack.Enabled).ToArray();
        AppendBox.ItemsSource = candidates;
        AppendBox.SelectedItem = target == null ? candidates.FirstOrDefault() :
            candidates.FirstOrDefault(row => Paths.Equals(row.Pack.FilePath, target));
        PackList.SelectedItem = rows.FirstOrDefault(row => Paths.Equals(row.Pack.FilePath, pick)) ??
            rows.FirstOrDefault(row => row.Valid) ?? rows.FirstOrDefault();

        // F5 先清空界面再重读目录。只在得到新的扫描结果后剔除已消失的文件。
        if (selection != null || rows.Count > 0 || active == null)
        {
            var available = rows.Where(row => row.CanMerge).Select(row => row.Pack.FilePath).ToHashSet(Paths);
            mergeOrder.RemoveAll(path => !available.Contains(path));
            if (include != null)
            {
                available.ExceptWith(mergeOrder);
                foreach (string path in include)
                    if (available.Remove(path)) mergeOrder.Add(path);
            }
        }
        PackHint.Visibility = Visible(rows.Count == 0);
        PackCount.Text = rows.Count.ToString("N0");
        updating = false;
        RefreshPriorities();
        // 实际图包变动可能使原来的追加目标或替换状态失效。
        OutputList.ItemsSource = null;
        ShowPage();
    }

    private void ShowPage()
    {
        ManageButton.IsChecked = managing;
        ConvertTab.IsChecked = !managing;
        LibraryPane.Visibility = Visible(managing);
        ConversionPane.Visibility = Visible(!managing);
        UpdatePack();
        if (!managing && OutputList.ItemsSource != null)
            UpdateOutput(keepList: true);
        else
            OutputFields();
    }

    private void Manage(object sender, RoutedEventArgs e)
    {
        bool library = sender == ManageButton;
        if (library == managing) return;
        // 两个页签共用已扫描的数据。保留目录树、合并顺序和当前对照图。
        managing = library;
        mode = library ? JobMode.Merge : conversionMode;
        State("");
        ShowPage();
        if (!managing && previewSource == null && preview == null) PreviewSelection();
    }

    private void PackSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!updating) UpdatePack();
    }

    private void UpdatePack()
    {
        string directory = CurrentPack?.Directory ?? OutputDirectory;
        OpenPackButton.Tag = directory;
        OpenPackButton.ToolTip = directory;
        OpenPackButton.IsEnabled = Directory.Exists(directory);
        Buttons();
    }

    private void PackScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportWidth > 0)
            PackHeader.Margin = new Thickness(20, 0, 20 + Math.Max(0, PackList.ActualWidth - e.ViewportWidth), 0);
    }

    // 行始终按图包加载顺序排列，合并优先级只影响本次输入序列。
    private void RefreshPriorities()
    {
        var priorities = new Dictionary<string, int>(Paths);
        foreach (string path in mergeOrder) priorities.Add(path, priorities.Count + 1);
        foreach (var row in rows) row.SetPriority(priorities.GetValueOrDefault(row.Pack.FilePath), priorities.Count);
        int available = rows.Count(row => row.CanMerge);
        int selected = rows.Count(row => row.Included);
        CheckAllPacks.IsEnabled = available != 0;
        CheckAllPacks.IsChecked = selected == 0 ? false : selected == available ? true : null;
        PackSelection.Text = $"已勾选 {selected:N0} 份";
    }

    private PackInfo[] MergeInputs() => rows.Where(row => row.Included)
        .OrderBy(row => row.Priority).Select(row => row.Pack).ToArray();

    private void UpdateManagement()
    {
        if (!managing) return;
        bool migrate = mode == JobMode.Migrate;
        PackAction.Text = migrate ? "迁移为" : "合并为";
        ReturnToMerge.Visibility = Visible(migrate);
        PackDestination.Text = ManagementStatus;
        PackDestination.ToolTip = ManagementStatus;
        var inputs = InputPacks();
        MergeSequence.Text = migrate ? MigrationTarget?.FilePath ?? "请选择要迁移的 1.x 图包。" :
            inputs.Length == 0 ? "游戏按文件名加载。调整本次合并顺序不会改变加载顺序。" :
            string.Join("  →  ", inputs.Select(p => p.Name)) + (inputs.Length < 2 ? "" : "   排在后面的包优先。");
        MergeSequence.ToolTip = inputs.Length == 0 ? MergeSequence.Text :
            string.Join("\n", inputs.Select((p, i) => $"{i + 1}   {p.FilePath}"));
        string summary = migrate ? "迁移 1.x 图包" : $"已选 {inputs.Length:N0} 个 BIN";
        ManageSummary.Text = inputs.Length == 0 ? (migrate ? "未选择旧版图包" : summary) :
            $"{summary} · {Size(inputs.Sum(p => p.Bytes))}";
    }

    private void MovePack(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var row = (PackRow)button.DataContext;
        int index = row.Priority - 1, next = index + ((string)button.Tag == "-1" ? -1 : 1);
        if (index < 0 || next < 0 || next >= mergeOrder.Count) return;
        (mergeOrder[index], mergeOrder[next]) = (mergeOrder[next], mergeOrder[index]);
        MergeChanged();
    }

    private void CheckPack(object sender, RoutedEventArgs e)
    {
        var check = (CheckBox)sender;
        var row = (PackRow)check.DataContext;
        if (!row.CanMerge) return;
        if (row.Included) mergeOrder.RemoveAt(row.Priority - 1);
        else mergeOrder.Add(row.Pack.FilePath);
        MergeChanged();
    }

    private void CheckAllBins(object sender, RoutedEventArgs e)
    {
        var uncheckedRows = rows.Where(row => row.CanMerge && !row.Included).ToArray();
        if (uncheckedRows.Length == 0) mergeOrder.Clear();
        else mergeOrder.AddRange(uncheckedRows.Select(row => row.Pack.FilePath));
        MergeChanged();
    }

    private void MergeChanged()
    {
        if (mode != JobMode.Merge) SwitchMode(JobMode.Merge);
        else
        {
            RefreshPriorities();
            UpdateOutput();
        }
    }

    private PackInfo PickPack(object sender)
    {
        var row = (PackRow)((Button)sender).DataContext;
        PackList.SelectedItem = row;
        return row.Pack;
    }

    private async void PreviewPack(object sender, RoutedEventArgs e) => await PreviewPackAsync(PickPack(sender));

    private void MigratePack(object sender, RoutedEventArgs e)
    {
        migrationFile = PickPack(sender).FilePath;
        SwitchMode(JobMode.Migrate);
        ManagementName.Focus();
    }

    private void EndMigration(object sender, RoutedEventArgs e) => SwitchMode(JobMode.Merge);

    private async void ChooseLegacy(object sender, RoutedEventArgs e)
    {
        var folder = new OpenFolderDialog { Title = "选择存放 1.x 纹理包的文件夹" };
        if (folder.ShowDialog(this) == true) await IncludePacks([folder.FolderName]);
    }

    private async void AddPacks(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "选择已有 BIN 文件",
            Filter = "纹理包 (*.bin)|*.bin",
            Multiselect = mode != JobMode.Append
        };
        if (Directory.Exists(OutputPath.Text)) picker.InitialDirectory = OutputPath.Text;
        if (picker.ShowDialog(this) == true) await IncludePacks(picker.FileNames);
    }

    private async Task IncludePacks(string[] files)
    {
        pathChosen = true;
        await Run("读取图包", async (token, _) =>
        {
            var loaded = await Task.Run(() => files.Select(path => PackManagement.Inspect(path, token)).ToArray());
            token.ThrowIfCancellationRequested();
            foreach (var pack in loaded)
            {
                if (installed.Any(p => Paths.Equals(p.FilePath, pack.FilePath))) continue;
                addedPacks.Add(pack.FilePath);
                extras.RemoveAll(p => Paths.Equals(p.FilePath, pack.FilePath));
                extras.Add(pack);
            }
            if (OutputPath.Text.Length == 0)
            {
                updating = true;
                OutputPath.Text = settings.Output.Length > 0 ? settings.Output :
                    graphics != null ? PackLayout.Current.At(graphics) : loaded[0].Directory;
                updating = false;
            }
            string first = loaded[0].FilePath;
            if (loaded[0].Legacy)
            {
                migrationFile = first;
                ShowMode(JobMode.Migrate, first, null);
            }
            else if (mode == JobMode.Append && files.Length == 1)
            {
                ListPacks(first);
                if (AppendTarget is { } target) UseTarget(target);
            }
            else ShowMode(JobMode.Merge, first, loaded.Select(pack => pack.FilePath).ToArray());
            var invalid = loaded.Where(p => !p.Valid).ToArray();
            if (invalid.Length != 0) State("部分图包无法读取", error: true,
                details: string.Join("\n", invalid.Select(p => $"{p.FilePath}  ·  {p.Error}")));
            else State("");
        });
    }

    private async void VerifyPack(object sender, RoutedEventArgs e)
    {
        var pack = PickPack(sender);
        var row = (PackRow)((Button)sender).DataContext;
        await Run("校验纹理包", async (token, progress) =>
        {
            var result = await Task.Run(() => PackManagement.Verify(pack, token, progress));
            var format = row.UpdateHint.Length == 0 ? row.Format : $"{row.Format}  ·  {row.UpdateHint}";
            State($"校验通过  ·  {format}", row.Advice.Length == 0 ? pack.FilePath : row.Advice + "\n" + pack.FilePath,
                $"{result.Count:N0} 张  ·  {Size(result.Bytes)}");
        });
    }

    private void TogglePack(object sender, RoutedEventArgs e) => _ = ChangePack(PickPack(sender), false);
    private void RemovePack(object sender, RoutedEventArgs e) => _ = ChangePack(PickPack(sender), true);

    private async Task ChangePack(PackInfo pack, bool remove)
    {
        string action = remove ? "移出" : pack.Enabled ? "停用" : "启用";
        string body = remove ? "移到 Removed 子目录，不会释放磁盘空间。" +
            (pack.Legacy ? "取回时需将整套文件手动移回，并去掉每个文件的 .removed 后缀。" : "可点“取回…”移回原目录。") :
            pack.Enabled ? "保留图包文件，重启游戏后不再加载。其他启用的图包仍可提供同一资源。" :
            "恢复图包的加载状态。重启游戏后，文件名靠后的图包优先。";
        if (!await Ask($"{action} {pack.Name}？", body, action, string.Join("\n", pack.Files))) return;
        await Run(action + "图包", async (token, _) =>
        {
            string path = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return remove ? PackManagement.Remove(pack) : PackManagement.SetEnabled(pack, !pack.Enabled);
            });
            if (addedPacks.Remove(pack.FilePath) && !remove) addedPacks.Add(path);
            if (remove) lastRemovedFolder = Path.GetDirectoryName(path);
            else
            {
                // 启停会改变路径。保留该包原有的勾选和顺序，避免把启停当成取消合并。
                int index = mergeOrder.FindIndex(file => Paths.Equals(file, pack.FilePath));
                if (index >= 0) mergeOrder[index] = path;
                if (Paths.Equals(migrationFile, pack.FilePath)) migrationFile = path;
            }
            await Completed($"已{action} {pack.Name}", path, selected: remove ? null : path);
        });
    }

    private async void ChooseRemoved(object sender, RoutedEventArgs e)
    {
        string folder = Path.Combine(CurrentPack?.Directory ?? OutputDirectory, "Removed");
        var picker = new OpenFileDialog
        {
            Title = "取回 BIN。1.x 图包请整套手动移回",
            Filter = "已移出的 BIN (*.bin.removed)|*.bin.removed",
            InitialDirectory = Directory.Exists(lastRemovedFolder) ? lastRemovedFolder :
                Directory.Exists(folder) ? folder : Path.GetDirectoryName(folder)
        };
        if (picker.ShowDialog(this) == true) await RetrievePack(picker.FileName);
    }

    private async Task RetrievePack(string file)
    {
        string? target = PackManagement.RetrievalTarget(file);
        if (target == null)
        {
            await Ask("请选择 Removed 目录中的单文件 BIN",
                "1.x 图包需整套取回。请把同组文件一起移回原图包目录，逐个去掉 .removed 后缀，并保留已有同名文件。",
                details: file);
            return;
        }
        await Run("取回图包", async (token, progress) =>
        {
            var part = PackPart.Read(file);
            if (Path.Exists(target))
            {
                State("无法取回同名图包", "请先移开同名文件。本次没有覆盖任何文件。", error: true, details: target);
                return;
            }
            if (!await Ask($"取回 {Path.GetFileName(target)}？", "校验后移回下列位置并启用。保留文件名中的前缀。",
                "取回并启用", file + "\n→ " + target))
            {
                State("已取消取回");
                return;
            }
            await Task.Run(() => PackManagement.Retrieve(part, token, progress));
            addedPacks.Add(target);
            await Completed("图包已取回", target, selected: target);
        });
    }

    private async void RestorePack(object sender, RoutedEventArgs e)
    {
        if (selection is not { VirtualRoot: false } source || active != null) return;
        var packs = installed.Where(pack => pack.Enabled).ToArray();
        if (packs.Length == 0) return;
        string files = string.Join("\n", packs.SelectMany(pack => pack.Valid ? pack.Files : [pack.FilePath]));
        if (!await Ask($"恢复原版并移除 {packs.Length:N0} 份图包？",
            "先核对原图和 XML。核对通过后，永久删除下列已启用图包，不进回收站。勾选范围不影响恢复，已停用和下级图包会保留。",
            "恢复原版", files, destructive: true)) return;
        await Run("恢复原版", async (token, progress) =>
        {
            var result = await Task.Run(() => PackManagement.Restore(source.Root, packs, token, progress));
            await Completed("已恢复原版", $"已移除包含 {result.Count:N0} 张图片的图包，原图和 XML 保留在原处。");
        });
    }
}
