using System.ComponentModel;
using System.IO;

namespace FMTextureOptimizer.Converter;

// 勾选状态向上汇总，分包边界只记用户直接选中的层级。逐个选完子目录仍可分别输出。
internal sealed class UiFolder(string key, string label, int count, long bytes) : INotifyPropertyChanged
{
    internal string Key => key;
    internal int Count => count;
    internal long Bytes => bytes;
    public string Label => parent == null && Key.Contains('/') ? Key : label;
    public string Id => "Group." + Key;
    public bool Enabled => count != 0;
    public string Quantity => $"{count:N0} 张";
    public string Size => MainWindow.Size(bytes);
    public string Hint => $"{Describe(Key)}  ·  {Quantity}  ·  {Size}";
    public List<UiFolder> Children { get; } = [];
    internal bool CanSplit => Children.Count(child => child.Enabled) > 1;
    public bool? Checked { get; private set; } = false;
    public bool Expanded
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Expanded)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private UiFolder? parent;
    private bool singleOutput;

    internal static string Describe(string key) => key switch
    {
        "." => "本层图片",
        _ when key.EndsWith("/.", StringComparison.Ordinal) => key[..^2] + "（仅本层图片）",
        _ => key
    };

    internal static List<UiFolder> Tree(SourceGroup[] groups)
    {
        var folders = groups.ToDictionary(g => g.Key,
            g => new UiFolder(g.Key, g.Key == "." ? "本层图片" : Path.GetFileName(g.Key), g.TotalCount, g.TotalBytes),
            StringComparer.OrdinalIgnoreCase);
        var root = new List<UiFolder>();
        foreach (var item in folders.Values)
        {
            int separator = item.Key.LastIndexOf('/');
            if (separator < 0 || !folders.TryGetValue(item.Key[..separator], out var parent)) root.Add(item);
            else
            {
                item.parent = parent;
                parent.Children.Add(item);
            }
        }

        foreach (var group in groups)
        {
            var folder = folders[group.Key];
            if (group.Count == 0 || folder.Children.Count == 0) continue;
            // 直属散图要能单独取消勾选，不能靠“父目录部分选中”猜测哪些散图可删除。
            folder.Children.Insert(0, new UiFolder(group.Key + "/.", "仅本层图片", group.Count, group.Bytes) { parent = folder });
        }
        return root;
    }

    internal void Choose(bool value)
    {
        CheckSubtree(value);
        for (var folder = parent; folder != null; folder = folder.parent)
        {
            folder.singleOutput = false;
            folder.UpdateChecked(Aggregate(folder.Children));
        }
    }

    internal void ChooseChildren()
    {
        // 直属散图和下级目录在树中同级。解除本层的合包标记后，每个子项各生成一包。
        Choose(true);
        singleOutput = false;
        Expanded = true;
    }

    private void CheckSubtree(bool value)
    {
        if (!Enabled) return;
        singleOutput = value;
        UpdateChecked(value);
        foreach (var child in Children) child.CheckSubtree(value);
    }

    private void UpdateChecked(bool? value)
    {
        Checked = value;
        PropertyChanged?.Invoke(this, new(nameof(Checked)));
    }

    internal static bool? Aggregate(IEnumerable<UiFolder> folders)
    {
        bool any = false, all = true;
        foreach (var folder in folders)
        {
            if (!folder.Enabled) continue;
            any |= folder.Checked != false;
            all &= folder.Checked == true;
        }
        return !any ? false : all ? true : null;
    }

    internal IEnumerable<UiFolder> Selected()
    {
        if (Checked == false) yield break;
        if (singleOutput) yield return this;
        else
            foreach (var folder in Children.SelectMany(child => child.Selected()))
                yield return folder;
    }

    internal IEnumerable<UiFolder> DescendantsAndSelf()
    {
        yield return this;
        foreach (var folder in Children.SelectMany(child => child.DescendantsAndSelf()))
            yield return folder;
    }
}
