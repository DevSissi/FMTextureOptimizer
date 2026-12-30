using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PixelRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public PixelRect Bounds, Work;
        public int Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private void PrepareWindow()
    {
        // 仅在窗口首次显示前适配所在屏幕。切页、扫描和手动缩放都不再调整窗口外框。
        SourceInitialized += (_, _) => FitWorkArea();
        AddHandler(Button.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if (SystemParameters.ClientAreaAnimation && e.OriginalSource is Button button &&
                button.Template.FindName("Face", button) is Grid { RenderTransform: ScaleTransform scale } face)
            {
                if (scale.IsFrozen) face.RenderTransform = scale = scale.CloneCurrentValue();
                var press = new DoubleAnimation(.977, 1, TimeSpan.FromMilliseconds(125))
                    { FillBehavior = FillBehavior.Stop, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, press);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, press);
            }
        }), true);
    }

    private ResourceDictionary? nightPalette;

    private void ToggleTheme(object sender, RoutedEventArgs e)
    {
        var themes = Resources.MergedDictionaries;
        bool dark = nightPalette == null;
        if (dark)
        {
            nightPalette = new ResourceDictionary { Source = new Uri("/FMTextureOptimizer.Converter;component/Dark.xaml", UriKind.Relative) };
            themes.Add(nightPalette);
        }
        else
        {
            themes.Remove(nightPalette!);
            nightPalette = null;
        }
        ApplyWindowTheme(this);
        ThemeGlyph.Text = dark ? "\uE706" : "\uE708";
    }

    // .NET 10 中动态切换原生标题栏和系统控件外观的 API 仍标记为试验性。
#pragma warning disable WPF0001
    internal void ApplyWindowTheme(Window window) =>
        window.ThemeMode = nightPalette != null ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001

    private void FitWorkArea()
    {
        var available = SystemParameters.WorkArea.Size;
        var hwnd = new WindowInteropHelper(this).Handle;
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitor))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            available.Width = (monitor.Work.Right - monitor.Work.Left) / dpi.DpiScaleX;
            available.Height = (monitor.Work.Bottom - monitor.Work.Top) / dpi.DpiScaleY;
        }
        MinWidth = Math.Min(MinWidth, available.Width);
        MinHeight = Math.Min(MinHeight, available.Height);
        Width = Math.Min(Width, available.Width);
        Height = Math.Min(Height, available.Height);
    }

    private static void Reveal(UIElement element)
    {
        element.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(.55, 1, TimeSpan.FromMilliseconds(135))
                { FillBehavior = FillBehavior.Stop });
    }

    private void PathFocus(object sender, KeyboardFocusChangedEventArgs e) => RefreshPath();
    private void PathResized(object sender, SizeChangedEventArgs e) => RefreshPath();

    private void RefreshPath()
    {
        CompactPath.Visibility = Visible(selection != null && !SourceFolder.IsKeyboardFocusWithin);
        CompactOutput.Visibility = Visible(!OutputPath.IsKeyboardFocusWithin);
        ShortPath.Text = selection?.Roots is { } sources
            ? $"{sources.Count:N0} 个文件夹   " + string.Join("、", sources.Keys)
            : paths.Length > 1 && selection != null
                ? $"{paths.Length:N0} 个文件夹   " + string.Join("、", paths.Select(path => Path.GetRelativePath(selection.Root, path)))
                : Compact(SourceFolder.Text, ShortPath);
        ShortOutput.Text = Compact(OutputPath.Text, ShortOutput);
    }

    // 保留盘符与最末几级。编辑、复制与悬停仍使用完整的用户路径。
    private static string Compact(string path, TextBlock text)
    {
        if (text.ActualWidth < 30) return path;
        var face = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
        var dpi = VisualTreeHelper.GetDpi(text).PixelsPerDip;
        bool Fits(string value)
        {
            var measure = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                face, text.FontSize, Brushes.Black, dpi);
            return measure.Width <= text.ActualWidth - 5;
        }
        if (Fits(path)) return path;
        var root = Path.GetPathRoot(path) ?? "";
        string prefix = root + "…";
        for (int i = root.Length; i < path.Length; i++)
            if (path[i] == '\\' && Fits(prefix + path[i..])) return prefix + path[i..];
        for (int i = Math.Max(0, path.Length - 100); i < path.Length; i++)
            if (!char.IsLowSurrogate(path[i]) && Fits("…" + path[i..])) return "…" + path[i..];
        return "…";
    }

    private void Hotkey(object sender, KeyEventArgs e)
    {
        if (dialog != null)
        {
            if (e.Key == Key.Escape) Reject(sender, e);
            return;
        }
        if (e.Key == Key.Escape && active != null) Stop();
        else if (e.Key == Key.F5 && !converting) Rescan(sender, e);
        else if (e.Key == Key.O && !converting && Keyboard.Modifiers == ModifierKeys.Control) Browse(sender, e);
        else if (e.Key == Key.Enter && !SourceFolder.IsKeyboardFocused &&
                 Keyboard.Modifiers == ModifierKeys.Control && ConvertButton.IsVisible && ConvertButton.IsEnabled) Start(sender, e);
        else return;
        e.Handled = true;
    }
}
