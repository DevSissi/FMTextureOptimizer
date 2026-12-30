using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private sealed class OutputName(string folder, string name)
    {
        internal string Folder => folder;
        public string Source => UiFolder.Describe(folder);
        public string Name { get; set; } = name;
    }

    private JobMode mode;
    private readonly Dictionary<string, string> names = new(Paths);
    private readonly Dictionary<JobMode, string> singleNames = new()
    {
        [JobMode.New] = "Main.bin", [JobMode.Merge] = "Merged.bin", [JobMode.Migrate] = "Migrated.bin"
    };

    private string FolderName(string key) => names.TryGetValue(key, out string? name) ? name : PackJobs.DefaultName(selection!, key);

    private bool CanPlan => !managing && !string.IsNullOrWhiteSpace(OutputPath.Text) &&
        (UsesFolders ? folders.Length != 0 : mode == JobMode.Merge ? rows.Count(row => row.Included) >= 2 :
            CurrentPack is { Valid: true, Legacy: true }) &&
        (mode != JobMode.Append || AppendTarget != null) &&
        (mode == JobMode.Separate ? folders.All(key => !string.IsNullOrWhiteSpace(FolderName(key))) :
            !string.IsNullOrWhiteSpace(NameBox.Text));

    private void SwitchMode(JobMode next)
    {
        managing = false;
        if (mode == next) ListPacks();
        else ModeBox.SelectedItem = ModeBox.Items.Cast<ComboBoxItem>().Single(item => (string)item.Tag == next.ToString());
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        mode = Enum.Parse<JobMode>((string)((ComboBoxItem)ModeBox.SelectedItem).Tag);
        ModeHint.Text = mode switch
        {
            JobMode.Separate => "勾选父目录会一起打包。右键可按下一级目录分包。",
            JobMode.New => "勾选的目录合成一份。右键可改为按下一级目录分包。",
            JobMode.Append => "新图优先。要保留目标包，请更改文件名或输出位置。",
            JobMode.Merge => "调整合并顺序不会改变游戏中的加载顺序。",
            _ => "复制原有压缩数据，保留旧版文件。"
        };
        State("");
        ListPacks();
        if (mode == JobMode.Append && AppendTarget != null) UseTarget(AppendTarget);
    }

    private void AppendChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && AppendTarget is { } target) UseTarget(target);
    }

    private void UseTarget(PackInfo target)
    {
        singleNames[JobMode.Append] = target.Name;
        OutputPath.Text = target.Directory;
        OutputFields();
    }

    private void OutputFields()
    {
        updating = true;
        bool separate = mode == JobMode.Separate;
        bool multiple = separate && folders.Length > 1;
        AppendRow.Visibility = Visible(mode == JobMode.Append);
        AppendBox.ToolTip = AppendTarget?.FilePath;
        NameBox.Visibility = Visible(!multiple);
        NameBox.IsEnabled = !separate || folders.Length == 1;
        NamesRow.Visibility = Visible(multiple);
        NameBox.Text = separate ? folders.Length == 1 ? FolderName(folders[0]) : "" :
            singleNames.GetValueOrDefault(mode, AppendTarget?.Name ?? "");
        if (multiple) ShowSplitNames();
        ConvertLabel.Text = mode switch
        {
            JobMode.Append or JobMode.Merge => "开始合并",
            JobMode.Migrate => "迁移图包",
            _ => "开始转换"
        };
        updating = false;
        UpdateOutput();
    }

    private void ShowSplitNames()
    {
        var files = folders.Select(key => PackJobs.NormalizeBinName(FolderName(key).Trim())).ToArray();
        string sample = string.Join("、", files.Take(3).Select(name => name ?? "文件名无效"));
        NamesSummary.Text = files.Length > 3 ? sample + "…" : sample;
        NamesSummary.ToolTip = string.Join("\n", folders.Select((key, i) =>
            $"{UiFolder.Describe(key)} → {files[i] ?? "文件名无效"}"));
        OutputSummary.Text = files.Contains(null) ? "请编辑无效的文件名" :
            files.Distinct(Paths).Count() != files.Length ? "分包文件名重复，请编辑文件名" :
            $"按目录生成 {files.Length:N0} 个 BIN";
    }

    private void NameChanged(object sender, TextChangedEventArgs e)
    {
        if (updating || !IsInitialized) return;
        if (mode == JobMode.Separate)
        {
            if (folders.Length == 1) names[folders[0]] = NameBox.Text;
        }
        else singleNames[mode] = NameBox.Text;
        UpdateOutput();
    }

    private async void EditNames(object sender, RoutedEventArgs e)
    {
        var items = folders.Select(key => new OutputName(key, FolderName(key))).ToArray();
        NameEditor.ItemsSource = items;
        bool save = await Ask("编辑文件名", "可省略 .bin。请为每个目录填写不同的文件名。", "保存", editor: NameEditor);
        NameEditor.ItemsSource = null;
        if (!save) return;
        foreach (var item in items) names[item.Folder] = item.Name.Trim();
        OutputFields();
    }

    private void OutputChanged(object sender, TextChangedEventArgs e)
    {
        if (!updating && IsInitialized) UpdateOutput();
    }

    private void ChooseOutput(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择 BIN 输出位置", InitialDirectory = OutputPath.Text };
        if (picker.ShowDialog(this) == true) OutputPath.Text = picker.FolderName;
    }

    private PackInfo[] InputPacks() => mode switch
    {
        JobMode.Merge => rows.Where(row => row.Included).Select(row => row.Pack).ToArray(),
        JobMode.Migrate when CurrentPack != null => [CurrentPack],
        JobMode.Append when AppendTarget != null => [AppendTarget],
        _ => []
    };

    private void UpdateOutput()
    {
        OutputPath.ToolTip = OutputPath.Text;
        RefreshPath();
        if (mode != JobMode.Separate || folders.Length <= 1) OutputSummary.Text = SingleSummary();
        OutputSummary.ToolTip = OutputSummary.Text + "\n点击“查看输出清单”核对输出路径和替换范围。";
        UpdateEstimate();
        Buttons();
    }

    private string OutputDirectory => OutputPath.Text.Trim().Trim('"');

    private string SingleSummary()
    {
        if (mode == JobMode.Append && AppendTarget == null) return "请选择目标 BIN";
        if (UsesFolders && folders.Length == 0) return "请勾选图片目录";
        if (mode == JobMode.Migrate && CurrentPack == null) return "请选择旧版图包";
        int inputs = mode == JobMode.Merge ? rows.Count(row => row.Included) : 0;
        if (mode == JobMode.Merge && inputs < 2) return $"已选 {inputs:N0} 个 BIN，至少勾选 2 个";
        string? name = PackJobs.NormalizeBinName(NameBox.Text.Trim());
        if (name == null) return "请输入有效的 BIN 文件名";
        string directory = OutputDirectory;
        if (!Path.IsPathFullyQualified(directory)) return "请填写完整的输出位置";
        string destination;
        try { destination = Path.Combine(Path.GetFullPath(directory), name); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "请检查输出位置";
        }

        // 输入时只比对已读图包。磁盘上的其他同名文件由输出清单和写入前的计划核对。
        bool replaces = installed.Concat(extras).Any(pack => Paths.Equals(pack.FilePath, destination));
        string action = mode switch
        {
            JobMode.Separate => "按目录生成 1 个 BIN",
            JobMode.Merge => $"将 {inputs:N0} 个 BIN 合并为 1 个",
            JobMode.Append => "合并为 1 个 BIN",
            JobMode.Migrate => "迁移为 1 个 BIN",
            _ => "合成 1 个 BIN"
        };
        if (replaces) return $"{action}，替换 {name}";
        if (mode == JobMode.Append) action += "，保留目标包";
        if (mode == JobMode.Merge) action += "，保留所选包";
        return $"{action}  ·  {name}";
    }

    private void UpdateEstimate()
    {
        long packBytes = InputPacks().Sum(pack => pack.Bytes);
        Estimate.Text = UsesFolders
            ? sampleRatio > 0 && chosenBytes > 0
                ? $"按预览样本估算约 {Size(packBytes + (long)(chosenBytes * sampleRatio))}，实际大小可能不同。"
                : "转换前请退出 FM27，确保输出位置有足够空间。"
            : packBytes == 0 ? "" : $"原包共 {Size(packBytes)}，确认写入前可查看预计占用。";
    }

    private JobRequest Request()
    {
        string output = OutputDirectory;
        if (!Path.IsPathFullyQualified(output)) throw new ArgumentException($"Expected an absolute output path: {output}");
        return new JobRequest(mode, output, mode == JobMode.Separate ? null : NameBox.Text.Trim(),
            UsesFolders ? selection : null, UsesFolders ? folders : null, InputPacks().Select(p => p.FilePath).ToArray(),
            mode == JobMode.Separate ? folders.Select(key => FolderName(key).Trim()).ToArray() : null,
            LowMemory: settings.LowMemory);
    }
}
