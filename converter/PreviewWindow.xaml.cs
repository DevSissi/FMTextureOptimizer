using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FMTextureOptimizer.Converter;

public partial class PreviewWindow : Window
{
    internal PreviewWindow(Window owner, PhotoPair pair)
    {
        InitializeComponent();
        Owner = owner;
        Icon = owner.Icon;
        Title = pair.LibraryOnly ? $"{pair.Path} · 原尺寸" : $"{pair.Path} · 原尺寸对照";
        if (pair.LibraryOnly)
        {
            RightTitle.Visibility = RightView.Visibility = Visibility.Collapsed;
            LeftTitle.Text = "本机图库";
            Grid.SetColumnSpan(LeftTitle, 3);
            Grid.SetColumnSpan(LeftView, 3);
        }
        MaxHeight = SystemParameters.WorkArea.Height * 0.9;
        MaxWidth = SystemParameters.WorkArea.Width * 0.95;
        int w = pair.Original.PixelWidth, h = pair.Original.PixelHeight;
        void FitPixels(DpiScale dpi)
        {
            Before.Width = After.Width = w / dpi.DpiScaleX;
            Before.Height = After.Height = h / dpi.DpiScaleY;
        }
        FitPixels(VisualTreeHelper.GetDpi(owner));
        DpiChanged += (_, e) => FitPixels(e.NewDpi);
        Before.Source = pair.Original;
        After.Source = pair.Converted;
        Info.Text = $"{w} × {h} 像素    转换后大小 {pair.Bytes:N0} 字节";
    }

    private void SyncScroll(object sender, ScrollChangedEventArgs e)
    {
        if (!IsLoaded || (e.HorizontalChange == 0 && e.VerticalChange == 0)) return;
        var other = sender == LeftView ? RightView : LeftView;
        if (e.HorizontalChange != 0) other.ScrollToHorizontalOffset(e.HorizontalOffset);
        if (e.VerticalChange != 0) other.ScrollToVerticalOffset(e.VerticalOffset);
    }
}
