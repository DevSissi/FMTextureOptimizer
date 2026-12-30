using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private sealed class PackRow(PackInfo pack, bool allowSelection, string status)
    {
        internal PackInfo Pack => pack;
        public string Name => pack.Name;
        public string Hint => pack.Valid ? pack.FilePath : pack.FilePath + "\n" + pack.Error;
        public string Status => pack.Valid ? status : "无法读取";
        public string Quantity => pack.Valid ? $"{pack.Count:N0} 张" : "—";
        public string Size => pack.Valid ? MainWindow.Size(pack.Bytes) : "—";
        public bool Included { get; set; }
        public bool CanMerge => pack.Valid && !pack.Legacy;
        public Visibility CheckVisibility => Visible(allowSelection);
    }

    private bool managing;
    private PackInfo[] installed = [];
    private readonly List<PackInfo> extras = [];
    private readonly ObservableCollection<PackRow> rows = [];
    private readonly Dictionary<string, int> mergeOrder = new(Paths);
    private PackInfo? CurrentPack => (PackList.SelectedItem as PackRow)?.Pack;
    private PackInfo? AppendTarget => (AppendBox.SelectedItem as PackRow)?.Pack;
    private bool UsesFolders => mode is JobMode.Separate or JobMode.New or JobMode.Append;

    private static (PackInfo[] Installed, PackInfo[] Others) ReadPacks(Selection? input, string output, CancellationToken token)
    {
        PackInfo[] local = input is { VirtualRoot: false } ? PackManagement.Installed(input.Root, token) : [];
        PackInfo[] others = output.Length == 0 || input != null && !input.VirtualRoot &&
            (Paths.Equals(output, input.Destination) || Paths.Equals(output, PackLayout.Legacy.At(input.Root)))
            ? [] : PackManagement.List(output, token);
        return (local, others);
    }

    private async Task ReloadPacks(string? selected = null)
    {
        string output = OutputPath.Text;
        var input = selection;
        var previous = extras.Select(p => p.FilePath).ToArray();
        var contents = await Task.Run(() =>
        {
            var (local, others) = ReadPacks(input, output, CancellationToken.None);
            var known = local.Concat(others).Select(p => p.FilePath).ToHashSet(Paths);
            var external = previous.Where(path => !known.Contains(path) && File.Exists(path))
                .Select(path => PackManagement.Inspect(path, CancellationToken.None));
            return (local, others: others.Concat(external).ToArray());
        });
        installed = contents.local;
        extras.Clear();
        extras.AddRange(contents.others);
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
        string? target = selected ?? AppendTarget?.FilePath;
        var chosen = rows.Where(row => row.Included).Select(row => row.Pack.FilePath).ToHashSet(Paths);
        if (include != null) chosen.UnionWith(include);
        bool merge = !managing && mode == JobMode.Merge;
        bool migrate = !managing && mode == JobMode.Migrate;
        bool library = managing || !UsesFolders;
        PackList.ItemsSource = rows;
        rows.Clear();
        int priority = 0;
        var all = installed.Concat(extras).DistinctBy(p => p.FilePath, Paths);
        if (merge && mergeOrder.Count > 0)
            all = all.OrderBy(pack => mergeOrder.GetValueOrDefault(pack.FilePath, int.MaxValue));
        foreach (var pack in all)
        {
            if (migrate && !pack.Legacy || merge && pack.Legacy) continue;
            string status = !pack.Enabled ? "已停用" : !installed.Contains(pack) ? "外部图包" : merge ? "已启用" :
                pack.Valid ? $"{++priority:00}  启用" : "无法读取";
            rows.Add(new PackRow(pack, merge, status) { Included = chosen.Contains(pack.FilePath) && pack.Valid });
        }
        var candidates = rows.Where(row => row.CanMerge && row.Pack.Enabled).ToArray();
        AppendBox.ItemsSource = candidates;
        AppendBox.SelectedItem = target == null ? candidates.FirstOrDefault() :
            candidates.FirstOrDefault(row => Paths.Equals(row.Pack.FilePath, target));
        PackList.SelectedItem = rows.FirstOrDefault(row => Paths.Equals(row.Pack.FilePath, pick)) ??
            rows.FirstOrDefault(row => row.Pack.Valid) ?? rows.FirstOrDefault();
        PackHint.Visibility = Visible(rows.Count == 0);
        PackHint.Text = migrate ? "请选择含旧版索引和纹理数据的目录。" :
            merge ? "添加至少两个 BIN，再勾选要合并的图包。" : "没有找到纹理包。";
        ModeRow.Visibility = Visible(!managing);
        ManageButton.Content = $"管理图包 ({installed.Length + extras.Count:N0})";
        ManageButton.Visibility = Visible(!managing);
        LibraryPane.Visibility = Visible(library);
        ManagementTools.Visibility = Visible(managing);
        Choices.Visibility = Visible(!library);
        Summary.Visibility = Visible(library || selection != null || mode == JobMode.Append);
        OutputPanel.Visibility = Visible(!managing);
        PackDetails.Visibility = Visible(managing);
        OrderTools.Visibility = Visible(merge);
        AddPacksButton.Content = migrate ? "选择 1.x 目录…" : managing ? "查看其他 BIN…" : "添加 BIN…";
        PackHeading.Text = managing ? "按文件名依次加载。同一资源以最后加载的图包为准。" :
            merge ? "勾选要合并的 BIN，下方的图包优先。" : "选择一份旧版纹理包";
        updating = false;
        UpdatePack();
    }

    private void Manage(object sender, RoutedEventArgs e)
    {
        managing = !managing;
        State("");
        ListPacks();
    }

    private void CombinePacks(object sender, RoutedEventArgs e)
    {
        if (CurrentPack?.Legacy == true) SwitchMode(JobMode.Migrate);
        else SwitchMode(JobMode.Merge);
    }

    private void PackSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!updating) UpdatePack();
    }

    private void UpdatePack()
    {
        var pack = CurrentPack;
        bool valid = pack?.Valid == true;
        VerifyButton.IsEnabled = ToggleButton.IsEnabled = RemoveButton.IsEnabled = valid;
        ToggleButton.Content = pack?.Enabled == false ? "启用" : "停用";
        CombineButton.Content = pack?.Legacy == true ? "迁移 1.x 图包…" : "合并多个 BIN…";
        UpButton.IsEnabled = PackList.SelectedIndex > 0;
        DownButton.IsEnabled = PackList.SelectedIndex >= 0 && PackList.SelectedIndex < rows.Count - 1;
        PackName.Text = pack?.Name ?? "尚未选择图包";
        PackLocation.Text = pack?.FilePath ?? "";
        PackLocation.ToolTip = PackLocation.Text;
        PackDescription.Text = pack == null ? "" : pack.Error ?? (pack.Legacy ? "1.x 图包可直接迁移，旧文件会保留。" :
            !pack.Enabled ? "已停用。启用后按文件名重新加入加载顺序。" :
            !installed.Contains(pack) ? "此文件位于当前图包目录之外，不计入本次恢复范围。" :
            "修改文件名前的数字可调整加载顺序。移出补充包后，其他仍启用的图包可以继续提供同一资源。");
        PackDescription.ToolTip = PackDescription.Text;
        OutputFields();
        PreviewSelection();
    }

    private void MovePack(object sender, RoutedEventArgs e)
    {
        int index = PackList.SelectedIndex;
        int next = index + (sender == UpButton ? -1 : 1);
        if (index < 0 || next < 0 || next >= rows.Count) return;
        rows.Move(index, next);
        mergeOrder.Clear();
        for (int i = 0; i < rows.Count; i++) mergeOrder.Add(rows[i].Pack.FilePath, i);
        PackList.SelectedIndex = next;
        PackList.ScrollIntoView(rows[next]);
        UpButton.IsEnabled = next > 0;
        DownButton.IsEnabled = next < rows.Count - 1;
        UpdateOutput();
    }

    private void CheckPack(object sender, RoutedEventArgs e)
    {
        var check = (CheckBox)sender;
        var row = (PackRow)check.DataContext;
        row.Included = check.IsChecked == true;
        PackList.SelectedItem = row;
        UpdateOutput();
    }

    private async void AddPacks(object sender, RoutedEventArgs e)
    {
        if (!managing && mode == JobMode.Migrate)
        {
            var folder = new OpenFolderDialog { Title = "选择存放 1.x 纹理包的文件夹" };
            if (folder.ShowDialog(this) == true) await IncludePacks([folder.FolderName]);
            return;
        }
        var picker = new OpenFileDialog
        {
            Title = "选择已有 BIN 文件",
            Filter = "纹理包 (*.bin)|*.bin",
            Multiselect = managing || mode != JobMode.Append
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
                extras.RemoveAll(p => Paths.Equals(p.FilePath, pack.FilePath));
                extras.Add(pack);
            }
            if (OutputPath.Text.Length == 0) OutputPath.Text = settings.Output.Length > 0 ? settings.Output :
                graphics != null ? PackLayout.Current.At(graphics) : loaded[0].Directory;
            if (!managing && files.Length > 1) SwitchMode(JobMode.Merge);
            else if (!managing && mode is JobMode.Separate or JobMode.New) managing = true;
            ListPacks(loaded[0].FilePath, files);
            if (!managing && mode == JobMode.Append && AppendTarget is { } target) UseTarget(target);
            var invalid = loaded.Where(p => !p.Valid).ToArray();
            if (invalid.Length != 0) State("部分图包无法读取", error: true,
                details: string.Join("\n", invalid.Select(p => $"{p.FilePath}  ·  {p.Error}")));
            else State("");
        });
    }

    private async void VerifyPack(object sender, RoutedEventArgs e)
    {
        if (CurrentPack is not { Valid: true } pack) return;
        await Run("校验纹理包", async (token, progress) =>
        {
            var result = await Task.Run(() => PackManagement.Verify(pack, token, progress));
            State("校验通过", pack.FilePath, $"{result.Count:N0} 张  ·  {Size(result.Bytes)}");
        });
    }

    private void TogglePack(object sender, RoutedEventArgs e) => _ = ChangePack(false);
    private void RemovePack(object sender, RoutedEventArgs e) => _ = ChangePack(true);

    private async Task ChangePack(bool remove)
    {
        if (CurrentPack is not { Valid: true } pack) return;
        string action = remove ? "移出" : pack.Enabled ? "停用" : "启用";
        string body = remove ? "文件将移到 Removed 子目录，不会释放磁盘空间。要重新加载，请移回原目录并去掉文件名末尾的 .removed。" :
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
            bool external = extras.RemoveAll(p => Paths.Equals(p.FilePath, pack.FilePath)) > 0;
            if (!remove && external) extras.Add(await Task.Run(() => PackManagement.Inspect(path, CancellationToken.None)));
            await Completed($"已{action} {pack.Name}", path, selected: remove ? null : path);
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
