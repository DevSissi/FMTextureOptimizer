using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FMTextureOptimizer.Converter;

public partial class PreviewWindow : Window
{
    private readonly PhotoPair pair;
    private int zoom = 1;

    internal PreviewWindow(MainWindow owner, PhotoPair pair)
    {
        this.pair = pair;
        Resources.MergedDictionaries.Add(owner.Resources);
        InitializeComponent();
        owner.ApplyWindowTheme(this);
        Owner = owner;
        Icon = owner.Icon;
        Title = pair.LibraryOnly ? "图包预览" : "原尺寸对照";
        Info.Text = pair.Path;
        Info.ToolTip = pair.Path;
        int w = pair.Original.PixelWidth, h = pair.Original.PixelHeight;
        Dimensions.Text = $"{w} × {h}";
        string size = $"{pair.Frame.Length:N0} 字节";
        if (pair.LibraryOnly)
        {
            RightTitle.Visibility = RightPane.Visibility = Visibility.Collapsed;
            LeftTitle.Text = $"图包中的第一张图片 · {pair.CodecName}";
            Grid.SetColumnSpan(LeftTitle, 3);
            Grid.SetColumnSpan(LeftPane, 3);
            Width = 580;
            Hint.Text = $"压缩帧大小 {size}";
        }
        else
        {
            RightTitle.Text = $"转换后 · {pair.CodecName}";
            After.Source = pair.Converted;
            Hint.Text = $"两侧同步缩放和滚动。转换后压缩帧大小 {size}。";
            if (w != pair.Frame.Width || h != pair.Frame.Height)
                Hint.Text += $"纹理已补齐到 {pair.Frame.Width} × {pair.Frame.Height}，这里仅对照原图区域。";
        }
        Height = Math.Min(Height, SystemParameters.WorkArea.Height * .9);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width * .95);
        Before.Source = pair.Original;
        Loaded += (_, _) => SetScale(VisualTreeHelper.GetDpi(this), center: true);
        DpiChanged += (_, e) => SetScale(e.NewDpi);
    }

    private void ChangeZoom(object sender, RoutedEventArgs e)
    {
        zoom = sender == Zoom100 ? 1 : 2;
        SetScale(VisualTreeHelper.GetDpi(this));
    }

    private void SetScale(DpiScale dpi, bool center = false)
    {
        // 缩放前记录视口中心在原图上的相对位置。100% 对应屏幕物理像素，不受系统缩放影响。
        double x = center || LeftView.ScrollableWidth == 0 ? .5 :
            (LeftView.HorizontalOffset + LeftView.ViewportWidth / 2) / LeftView.ExtentWidth;
        double y = center || LeftView.ScrollableHeight == 0 ? .5 :
            (LeftView.VerticalOffset + LeftView.ViewportHeight / 2) / LeftView.ExtentHeight;
        Before.Width = After.Width = pair.Original.PixelWidth * zoom / dpi.DpiScaleX;
        Before.Height = After.Height = pair.Original.PixelHeight * zoom / dpi.DpiScaleY;
        Mark(Zoom100, zoom == 1);
        Mark(Zoom200, zoom == 2);
        UpdateLayout();
        LeftView.ScrollToHorizontalOffset(LeftView.ExtentWidth * x - LeftView.ViewportWidth / 2);
        LeftView.ScrollToVerticalOffset(LeftView.ExtentHeight * y - LeftView.ViewportHeight / 2);

        static void Mark(Button button, bool selected)
        {
            button.SetResourceReference(BackgroundProperty, selected ? "Selected" : "Surface");
            button.SetResourceReference(BorderBrushProperty, selected ? "Accent" : "Edge");
        }
    }

    private void SyncScroll(object sender, ScrollChangedEventArgs e)
    {
        if (!IsLoaded || pair.LibraryOnly) return;
        var other = sender == LeftView ? RightView : LeftView;
        if (e.HorizontalChange != 0 && e.HorizontalOffset != other.HorizontalOffset)
            other.ScrollToHorizontalOffset(e.HorizontalOffset);
        if (e.VerticalChange != 0 && e.VerticalOffset != other.VerticalOffset)
            other.ScrollToVerticalOffset(e.VerticalOffset);
    }
}
