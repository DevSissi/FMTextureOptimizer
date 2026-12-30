using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private CancellationTokenSource? preview;
    private Selection? previewSource;
    private int previewPosition;
    private PhotoPair? pair;
    private double sampleRatio;

    private void ClearPreview(string message)
    {
        previewSource = null;
        PreviewPages.Visibility = Visibility.Collapsed;
        ResetPhoto(message);
    }

    private void ResetPhoto(string message)
    {
        preview?.Cancel();
        sampleRatio = 0;
        pair = null;
        Before.Source = After.Source = null;
        Samples.Visibility = CompareButton.Visibility = Visibility.Collapsed;
        PreviewFile.Text = "";
        PreviewFile.ToolTip = null;
        EmptyText.Text = message;
        EmptyText.Visibility = Visibility.Visible;
        UpdateEstimate();
    }

    private void PreviewSelection(string? preferred = null)
    {
        if (managing || !UsesFolders || selection == null) ClearPreview("选择文件夹后预览转换效果");
        else if (preferred == null && folders.Length == 0) ClearPreview("单击目录预览转换效果");
        else _ = ShowPhoto(selection, preferred == null ? folders : [preferred]);
    }

    private void PreviousPhoto(object sender, RoutedEventArgs e) => TurnPage(-1);
    private void NextPhoto(object sender, RoutedEventArgs e) => TurnPage(1);

    private void TurnPage(int step)
    {
        if (previewSource is not { } source) return;
        int count = source.Files.Count;
        previewPosition = (previewPosition + count + step) % count;
        _ = ShowPhoto(source, null);
    }

    private async Task ShowPhoto(Selection source, string[]? scope)
    {
        if (scope == null) ResetPhoto("正在读取预览…");
        else ClearPreview("正在读取预览…");
        int? page = scope == null ? previewPosition : null;
        using var current = new CancellationTokenSource();
        preview = current;
        try
        {
            // 快速切换时只为最后一次请求解码。翻页复用同一目录范围，避免每次都筛选整个图库。
            await Task.Delay(100, current.Token);
            var (filtered, photo) = await Task.Run(() =>
            {
                var input = scope == null ? source : PackJobs.Filter(source, scope);
                return (input, PhotoPair.Create(input, current.Token, page));
            }, current.Token);
            if (current.IsCancellationRequested || preview != current) return;
            int count = filtered.Files.Count;
            if (count == 0)
            {
                EmptyText.Text = "此目录没有可预览的图片";
                return;
            }
            previewSource = filtered;
            previewPosition = photo?.Position ?? page ?? 0;
            var item = filtered.Files[previewPosition];
            PreviewFile.Text = Path.GetFileName(item.Path);
            PreviewFile.ToolTip = item.Source(filtered.Root);
            PreviewPages.Visibility = Visibility.Visible;
            PreviewPages.IsEnabled = count > 1;
            PageNumber.Text = $"{previewPosition + 1} / {count}";
            if (photo == null)
            {
                EmptyText.Text = "无法预览，请检查原图是否存在且可读取";
                return;
            }
            pair = photo;
            if (item.Size > 0 && new JobFolders(folders).Find(item.Group) >= 0)
                sampleRatio = photo.Bytes / (double)item.Size;
            EmptyText.Visibility = Visibility.Collapsed;
            // WIC 保留原图的 DPI，BC3 预览是 96 DPI。用相同像素画布对齐半透明边缘。
            Before.Width = After.Width = photo.Original.PixelWidth;
            Before.Height = After.Height = photo.Original.PixelHeight;
            Before.Source = photo.Original;
            After.Source = photo.Converted;
            Samples.Visibility = CompareButton.Visibility = Visibility.Visible;
            UpdateEstimate();
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (current != preview || current.IsCancellationRequested) return;
            // Windows DDS 解码器仅用于预览，不影响纹理包编码。
            System.Diagnostics.Debug.WriteLine($"Preview unavailable: {error}");
            EmptyText.Text = error is OutOfMemoryException ? "预览这张图时内存不足" : "无法显示预览";
        }
        finally
        {
            if (preview == current) preview = null;
        }
    }

    private void PreviewResized(object sender, SizeChangedEventArgs e) => PositionSplit();
    private void SplitChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Samples.IsVisible) PositionSplit();
    }

    private void PositionSplit()
    {
        double width = Samples.ActualWidth, height = Samples.ActualHeight;
        double x = width * (ComparisonSlider.Value / 100);
        OriginalLayer.Clip = new RectangleGeometry(new Rect(0, 0, x, height));
        ConvertedLayer.Clip = new RectangleGeometry(new Rect(x, 0, width - x, height));
        Canvas.SetLeft(SplitLine, x - 2);
        Canvas.SetLeft(SplitGrip, Math.Clamp(x - 12, 0, Math.Max(0, width - 24)));
        Canvas.SetTop(SplitGrip, Math.Max(0, height * .79 - 12));
    }

    private void StartSplit(object sender, MouseButtonEventArgs e)
    {
        ComparisonSlider.Focus();
        ComparisonSlider.CaptureMouse();
        DragSplit(sender, e);
    }

    private void DragSplit(object sender, MouseEventArgs e)
    {
        if (!ComparisonSlider.IsMouseCaptured) return;
        ComparisonSlider.Value = Math.Clamp(e.GetPosition(Samples).X / Samples.ActualWidth * 100, 0, 100);
        e.Handled = true;
    }

    private void EndSplit(object sender, MouseButtonEventArgs e)
    {
        ComparisonSlider.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Compare(object sender, RoutedEventArgs e)
    {
        if (pair != null) new PreviewWindow(this, pair).ShowDialog();
    }

    private async Task PreviewPackAsync(PackInfo pack)
    {
        await Run("读取图包预览", async (token, _) =>
        {
            var photo = await Task.Run(() =>
            {
                using var input = pack.Open(token);
                token.ThrowIfCancellationRequested();
                return PhotoPair.FromBin(input, 0);
            }, token);
            token.ThrowIfCancellationRequested();
            State("");
            new PreviewWindow(this, photo).ShowDialog();
        });
    }
}
