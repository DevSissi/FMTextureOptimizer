using System.ComponentModel;
using System.IO;
using System.Windows;

namespace FMTextureOptimizer.Converter;

// 勾选决定范围，独立输出只改变已选内容的归属。取消勾选和切换输出方式都保留分包意图。
internal sealed class UiFolder(string key, string label, int count, long bytes) : INotifyPropertyChanged
{
    internal string Key => key;
    internal int Count => count;
    internal long Bytes => bytes;
    public string Label => parent == null && Key.Contains('/') ? Key : label;
    public string Id => "Group." + Key;
    public string SeparateId => "Separate." + Key;
    public string ChildrenId => "Children." + Key;
    public string OnlyId => "Only." + Key;
    public string OpenId => "Open." + Key;
    public string DeleteId => "Delete." + Key;
    public bool Enabled => count != 0;
    public string Quantity => $"{count:N0}";
    public string Size => MainWindow.Size(bytes);
    public string Hint => $"{Describe(Key)}  ·  {Quantity} 张  ·  {Size}";
    public bool IsRoot => parent == null;
    private int Level => parent == null ? 0 : parent.Level + 1;
    public Thickness Indent => new(Math.Min(Level, 3) * 22, 0, 0, 0);
    public List<UiFolder> Children { get; } = [];
    private bool CanSeparate => !IsRoot && !Key.EndsWith("/.", StringComparison.Ordinal);
    private IEnumerable<UiFolder> SelectedChildren => Children.Where(child => child.CanSeparate && child.Checked != false);
    internal bool CanSplit => Children.Count(child => child.Checked != false) > 1 && SelectedChildren.Any(child => !child.Separate);
    public bool Separate { get; internal set; }
    public bool? ChildrenSeparate { get; private set; }
    public bool ShowSeparate { get; private set; }
    public bool ShowChildren { get; private set; }
    public bool CanToggle => Checked != false;
    public bool CanToggleChildren { get; private set; }
    public string Target { get; private set; } = "—";
    public bool HighlightTarget { get; private set; }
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
    private int outputCount;
    private string? outputKey;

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
            folder.UpdateChecked(Aggregate(folder.Children));
    }

    internal void ChooseOnly(IEnumerable<UiFolder> roots)
    {
        foreach (var root in roots) root.Choose(false);
        Choose(true);
        if (CanSeparate) Separate = true;
    }

    internal void SplitChildren(bool value)
    {
        foreach (var child in SelectedChildren) child.Separate = value;
    }

    private void CheckSubtree(bool value)
    {
        if (!Enabled) return;
        UpdateChecked(value);
        foreach (var child in Children) child.CheckSubtree(value);
    }

    private void UpdateChecked(bool? value)
    {
        if (Checked == value) return;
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
        if (Checked == true) yield return this;
        else
            foreach (var folder in Children.SelectMany(child => child.Selected()))
                yield return folder;
    }

    /// <summary>按最近的分包边界归集已勾选的范围。传入 split 时只预演拆分该目录，不改动行内结果。</summary>
    internal static OutputGroup[] OutputGroups(IEnumerable<UiFolder> roots, UiFolder? split = null)
    {
        var groups = new List<OutputGroup>();

        void Package(UiFolder owner)
        {
            int position = groups.Count;
            var scope = new List<string>();
            Visit(owner, owner.Key, scope);
            if (scope.Count != 0) groups.Insert(position, new(owner.Key, scope.ToArray()));
        }

        void Visit(UiFolder node, string key, List<string> scope)
        {
            int start = scope.Count, before = groups.Count;
            foreach (var child in node.Children)
            {
                if (child.Checked == false) continue;
                if (child.CanSeparate && (child.Separate || node == split)) Package(child);
                else Visit(child, key, scope);
            }
            // 整个子树只属于当前包时收拢为一条路径。若已拆出子包，就只保留其余分支与直属散图。
            int nested = groups.Count - before;
            if (node.Checked == true && nested == 0)
            {
                scope.RemoveRange(start, scope.Count - start);
                scope.Add(node.Key);
            }
            if (split != null) return;
            bool included = scope.Count != start;
            node.outputCount = nested + (included ? 1 : 0);
            node.outputKey = included ? key : groups[before].Key;
        }

        foreach (var root in roots)
            if (root.Checked != false) Package(root);
        return groups.ToArray();
    }

    internal void DisplayTarget(bool separate, Func<string, string> fileName)
    {
        ShowSeparate = separate && CanSeparate;
        ShowChildren = separate && Children.Any(child => child.CanSeparate && child.Enabled);
        CanToggleChildren = ShowChildren && SelectedChildren.Any();
        ChildrenSeparate = !CanToggleChildren || !SelectedChildren.Any(child => child.Separate) ? false :
            SelectedChildren.All(child => child.Separate) ? true : null;
        Target = Checked == false ? "—" : separate && outputCount > 1 ? $"{outputCount:N0} 个 BIN" : fileName(outputKey!);
        HighlightTarget = Checked != false && (IsRoot || separate && (Separate || outputCount > 1));
        PropertyChanged?.Invoke(this, new(null));
    }

    internal IEnumerable<UiFolder> DescendantsAndSelf()
    {
        yield return this;
        foreach (var folder in Children.SelectMany(child => child.DescendantsAndSelf()))
            yield return folder;
    }
}
