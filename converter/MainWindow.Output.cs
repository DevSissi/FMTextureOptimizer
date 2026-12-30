using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private sealed class OutputName(string source, string name)
    {
        public string Source => source;
        public string Name { get; set; } = name;
    }

    private const string EstimateBasis = "按当前预览样本估算，实际大小会受图片内容和重复数据影响。";

    private sealed class OutputRow(JobOutput output, string scope) : INotifyPropertyChanged
    {
        private readonly long bytes = output.SourceBytes;
        public string Name { get; } = Path.GetFileName(output.Destination);
        public string Scope => scope;
        public string Quantity { get; } = $"  ·  原图 {output.Count:N0} 张";
        public bool Replaces { get; } = output.Replaces;
        public string Action => Replaces ? "替换" : "新建";
        public string Details { get; } = string.Join("\n", new[] { output.Destination }.Concat(output.Packs)
            .Concat(output.Folders.Select(UiFolder.Describe)));
        public string Volume { get; private set; } = "";
        public string Basis => EstimateBasis;
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void EstimateVolume(double ratio)
        {
            Volume = ratio > 0 ? "约 " + Size((long)(bytes * ratio)) : "";
            PropertyChanged?.Invoke(this, new(nameof(Volume)));
        }
    }

    private JobMode mode, conversionMode;
    private readonly Dictionary<string, string> names = new(Paths);
    private readonly Dictionary<JobMode, string> singleNames = new()
    {
        [JobMode.New] = "Main.bin", [JobMode.Merge] = "Merged.bin", [JobMode.Migrate] = "Migrated.bin"
    };
    private string? appendFile;
    private string[] splitFiles = [];
    private int outputRevision;
    private string OutputDirectory => OutputPath.Text.Trim().Trim('"');
    private string ManagementStatus { get; set; } = "";
    private string? ManagementFile => PackJobs.NormalizeBinName(ManagementName.Text.Trim());
    private bool CanPlan { get; set; }

    private void SwitchMode(JobMode next) => ShowMode(next, null, null);

    private void ShowMode(JobMode next, string? selected, string[]? include)
    {
        mode = next;
        managing = !UsesFolders;
        if (!managing) conversionMode = mode;
        State("");
        ListPacks(selected, include);
        if (mode == JobMode.Append && AppendTarget is { } target) UseTarget(target);
    }

    private void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (!updating && sender is RadioButton { Tag: string tag }) SwitchMode(Enum.Parse<JobMode>(tag));
    }

    private void FitModeHint(object sender, SizeChangedEventArgs e) =>
        ModeHint.Visibility = e.NewSize.Width < 208 ? Visibility.Hidden : Visibility.Visible;

    private void AppendChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && AppendTarget is { } target) UseTarget(target);
    }

    private void UseTarget(PackInfo target)
    {
        if (!Paths.Equals(appendFile, target.FilePath) || !singleNames.ContainsKey(JobMode.Append))
        {
            appendFile = target.FilePath;
            singleNames[JobMode.Append] = target.Name;
        }
        updating = true;
        if (!manualOutput) OutputPath.Text = target.Directory;
        updating = false;
        OutputFields();
    }

    private void OutputFields()
    {
        updating = true;
        if (managing) ManagementName.Text = singleNames[mode];
        else
        {
            SeparateMode.IsChecked = mode == JobMode.Separate;
            NewMode.IsChecked = mode == JobMode.New;
            AppendMode.IsChecked = mode == JobMode.Append;
            ModeHint.Text = mode switch
            {
                JobMode.Separate => "子目录可单独导出，其余仍归父包。",
                JobMode.New => "所有勾选的图片合成一份。",
                _ => "新图优先，改名可保留目标包。"
            };
            AppendRow.Visibility = Visible(mode == JobMode.Append);
            AppendBox.ToolTip = AppendTarget?.FilePath;
            EditNamesButton.IsEnabled = folders.Length != 0 && (mode != JobMode.Append || AppendTarget != null);
            if (mode == JobMode.Separate)
            {
                splitFiles = SplitNames(outputGroups);
                var byFolder = new Dictionary<string, string>(splitFiles.Length, Paths);
                for (int i = 0; i < splitFiles.Length; i++) byFolder.Add(outputGroups[i].Key, splitFiles[i]);
                UpdateFolderTargets(key => byFolder[key]);
            }
            else
            {
                string name = mode == JobMode.Append && AppendTarget == null ? "—" : SingleName;
                UpdateFolderTargets(_ => name);
            }
        }
        updating = false;
        UpdateOutput();
    }

    private string SingleName => singleNames.GetValueOrDefault(mode, AppendTarget?.Name ?? "");

    private string[] SplitNames(OutputGroup[] groups)
    {
        if (groups.Length == 0) return [];
        var files = PackJobs.DefaultNames(selection!, groups);
        for (int i = 0; i < files.Length; i++)
            if (names.TryGetValue(groups[i].Key, out string? name)) files[i] = name;
        return files;
    }

    private void NameChanged(object sender, TextChangedEventArgs e)
    {
        if (updating || !IsInitialized || !managing) return;
        singleNames[mode] = ManagementName.Text;
        UpdateOutput();
    }

    private async void EditNames(object sender, RoutedEventArgs e)
    {
        bool split = mode == JobMode.Separate;
        var files = split ? splitFiles : [SingleName];
        var items = files.Select((name, i) => new OutputName(split ? UiFolder.Describe(outputGroups[i].Key) :
            mode == JobMode.Append ? $"追加到 {AppendTarget!.Name}" : "合成一个 BIN", name)).ToArray();
        string note = files.Length == 1 ? "可省略 .bin。" : "可省略 .bin。请为每份图包填写不同的文件名。";
        NameEditor.ItemsSource = items;
        while (await Ask("编辑文件名", note, "保存", editor: NameEditor))
        {
            var normalized = items.Select(item => PackJobs.NormalizeBinName(item.Name.Trim())).ToArray();
            if (normalized.Contains(null)) note = "文件名不能为空，也不能包含路径或特殊符号。";
            else if (normalized.Distinct(Paths).Count() != normalized.Length) note = "文件名重复，请为每份图包填写不同的名称。";
            else
            {
                if (split)
                {
                    for (int i = 0; i < files.Length; i++)
                        if (normalized[i] != files[i]) names[outputGroups[i].Key] = normalized[i]!;
                }
                else singleNames[mode] = normalized[0]!;
                OutputFields();
                break;
            }
        }
        NameEditor.ItemsSource = null;
    }

    private PackInfo[] InputPacks() => mode switch
    {
        JobMode.Merge => MergeInputs(),
        JobMode.Migrate when MigrationTarget != null => [MigrationTarget],
        JobMode.Append when AppendTarget != null => [AppendTarget],
        _ => []
    };

    private string? OutputProblem(PackInfo[] packs)
    {
        if (mode == JobMode.Merge && packs.Length < 2) return "至少勾选两个 BIN。靠后的图包优先。";
        if (mode == JobMode.Migrate && packs.Length == 0) return "请选择旧版图包。";
        if (mode == JobMode.Append && packs.Length == 0) return "请选择要追加的目标 BIN。";
        if (UsesFolders && folders.Length == 0) return "勾选图片目录后，在这里核对文件名和范围。";
        if (!Path.IsPathFullyQualified(OutputDirectory)) return "请填写完整的输出位置。";
        if (managing && ManagementFile == null) return "请输入有效的 BIN 文件名。";
        if (mode == JobMode.Separate && splitFiles.Distinct(Paths).Count() != splitFiles.Length)
            return "分包文件名重复，请编辑文件名。";
        return null;
    }

    private JobRequest Request()
    {
        string output = OutputDirectory;
        if (!Path.IsPathFullyQualified(output)) throw new ArgumentException($"Expected an absolute output path: {output}");
        bool split = mode == JobMode.Separate;
        return new JobRequest(mode, output, split ? null : SingleName.Trim(),
            UsesFolders ? selection : null, UsesFolders ? folders : null, InputPacks().Select(p => p.FilePath).ToArray(),
            split ? splitFiles : null, LowMemory: LowMemory.IsChecked == true)
        {
            Groups = split ? outputGroups : null
        };
    }

    private void UpdateOutput(bool keepList = false)
    {
        int revision = ++outputRevision;
        OutputPath.ToolTip = OutputPath.Text;
        RefreshPath();
        var packs = InputPacks();
        ConvertLabel.Text = mode switch
        {
            JobMode.Merge => packs.Length == 0 ? "合并所选" : $"合并所选 ({packs.Length:N0})",
            JobMode.Migrate => "迁移图包",
            JobMode.Append => "开始追加",
            JobMode.New => "合成一个 BIN",
            _ => "开始转换"
        };
        string? problem = OutputProblem(packs);
        CanPlan = problem == null;
        if (managing)
        {
            ManagementStatus = problem ?? "正在核对输出位置…";
            UpdateManagement();
        }
        else if (!keepList || problem != null)
        {
            OutputList.ItemsSource = null;
            OutputHint.Visibility = Visible(problem != null);
            OutputHint.Text = problem ?? "";
            OutputHint.ToolTip = null;
            int count = mode == JobMode.Separate ? outputGroups.Length : 1;
            OutputSummary.Text = problem == null ? $"将生成 {count:N0} 个 BIN" : "";
        }
        UpdateEstimate();
        Buttons();
        if (CanPlan) _ = PreviewOutputs(revision, keepList);
    }

    private async Task PreviewOutputs(int revision, bool keepList)
    {
        // 连续编辑路径或快速勾选时只核对最后一次选择。网络盘的查询可能晚于下一次请求返回。
        await Task.Delay(OutputPath.IsKeyboardFocusWithin || ManagementName.IsKeyboardFocusWithin ? 210 : 45);
        if (closing || revision != outputRevision) return;
        var request = Request();
        JobPlan plan;
        try { plan = await Task.Run(() => PackJobs.Plan(request)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidDataException or NotSupportedException or OutOfMemoryException)
        {
            if (closing || revision != outputRevision) return;
            string text = error is UnauthorizedAccessException ? "没有权限读取输入或输出位置。"
                : error is OutOfMemoryException ? "核对清单时内存不足，请减少勾选范围。"
                : "无法核对清单，请检查文件名和路径。";
            if (managing)
            {
                ManagementStatus = text;
                UpdateManagement();
            }
            else
            {
                OutputList.ItemsSource = null;
                OutputSummary.Text = "";
                OutputHint.Visibility = Visibility.Visible;
                OutputHint.Text = text;
                OutputHint.ToolTip = error.Message;
            }
            return;
        }
        if (closing || revision != outputRevision) return;
        if (managing)
        {
            var output = plan.Outputs[0];
            string name = Path.GetFileName(output.Destination);
            ManagementStatus = output.Replaces ? $"替换 {name}" : $"新建 {name}，保留原包";
            UpdateManagement();
            return;
        }

        if (mode == JobMode.Append)
        {
            var output = plan.Outputs[0];
            OutputSummary.Text = Paths.Equals(output.Destination, output.Packs[0]) ? "将替换目标 BIN" :
                output.Replaces ? "替换同名 BIN，保留目标包" : "另存 1 个 BIN，保留目标包";
        }
        // 仅切回页签时，后台核对磁盘上的目标是否已变。状态没变就保留行和滚动位置。
        if (keepList && OutputList.ItemsSource is OutputRow[] previous &&
            previous.Select(row => row.Replaces).SequenceEqual(plan.Outputs.Select(output => output.Replaces))) return;
        OutputHint.Visibility = Visibility.Collapsed;
        var top = roots.ToDictionary(node => node.Key, Paths);
        string Sources(JobOutput output)
        {
            // 整棵目录入一包时列出直属内容。部分拆分后只显示计划实际留下的范围。
            if (output.Folders is [var folder] && top.TryGetValue(folder, out var root) && root.Children.Count != 0)
                return string.Join("、", root.Children.Where(child => child.Enabled).Select(child => child.Label));
            return string.Join("、", output.Folders.Select(UiFolder.Describe));
        }
        OutputList.ItemsSource = plan.Outputs.Select(output => new OutputRow(output, Sources(output))).ToArray();
        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        if (managing) return;
        // 合并前无法判断会移除或复用多少旧纹理，只将已勾选的原图用于转换估算。
        double ratio = mode != JobMode.Append && chosenBytes > 0 ? sampleRatio : 0;
        Estimate.Text = ratio > 0 ? "预计输出 " + Size((long)(chosenBytes * ratio)) : "";
        Estimate.ToolTip = EstimateBasis;
        if (OutputList.ItemsSource is OutputRow[] items)
            foreach (var row in items) row.EstimateVolume(ratio);
    }
}
