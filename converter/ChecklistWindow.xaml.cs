using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace FMTextureOptimizer.Converter;

internal sealed record ChecklistRow(string Label, string Value, bool? Replaces = null, string Statistics = "",
                                    string? Destination = null)
{
    public bool IsOutput => Replaces.HasValue;

    internal static string Describe(IEnumerable<ChecklistRow> rows)
    {
        var text = new StringBuilder();
        foreach (var row in rows)
        {
            if (row.IsOutput) text.AppendLine();
            text.Append(row.Label).Append("  ").AppendLine(row.Destination ?? row.Value);
            if (row.Statistics.Length > 0) text.AppendLine(row.Statistics);
        }
        return text.ToString().TrimEnd();
    }
}

public partial class ChecklistWindow : Window
{
    private readonly ChecklistRow[] rows;

    internal ChecklistWindow(MainWindow owner, string summary, ChecklistRow[] rows)
    {
        this.rows = rows;
        Resources.MergedDictionaries.Add(owner.Resources);
        InitializeComponent();
        owner.ApplyWindowTheme(this);
        Owner = owner;
        Icon = owner.Icon;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width * .95);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height * .9);
        Summary.Text = summary;
        Entries.ItemsSource = rows;
    }

    private void CopyList(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Summary.Text + Environment.NewLine + ChecklistRow.Describe(rows));
            CopyStatus.Text = "已复制全部清单";
        }
        catch (ExternalException)
        {
            CopyStatus.Text = "剪贴板暂时不可用，请稍后再试。";
        }
    }
}
