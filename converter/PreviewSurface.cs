using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private readonly SemaphoreSlim previewWorker = new(1, 1);
    private CancellationTokenSource? preview;
    private Selection? previewSource;
    private int? previewPosition;
    private PhotoPair? pair;

    private void ClearPreview(string message)
    {
        previewSource = null;
        previewPosition = null;
        PreviewPages.Visibility = Visibility.Collapsed;
        ResetPhoto(message);
    }

    private void ResetPhoto(string message)
    {
        preview?.Cancel();
        pair = null;
        Before.Source = After.Source = null;
        Samples.Visibility = CompareButton.Visibility = Visibility.Collapsed;
        PreviewFile.Text = "";
        PreviewFile.ToolTip = null;
        EmptyText.Text = message;
        EmptyText.Visibility = Visibility.Visible;
    }

    private void PreviewSelection(string? preferred = null)
    {
        if (managing || !UsesFolders || selection == null) ClearPreview("选择文件夹后预览转换效果");
        else if (preferred == null && folders.Length == 0) ClearPreview("单击目录预览转换效果");
        else _ = ShowPhoto(selection, preferred == null ? folders : [preferred]);
    }

    private void PreviousPhoto(object sender, RoutedEventArgs e) => TurnPage(-1);
    private void NextPhoto(object sender, RoutedEventArgs e) => TurnPage(1);

    private void RefreshCompressionPreview()
    {
        if (!managing && previewSource is { } source) _ = ShowPhoto(source, null);
    }

    private void TurnPage(int step)
    {
        if (previewSource is not { } source) return;
        int count = source.Files.Count;
        previewPosition = (previewPosition.GetValueOrDefault() + count + step) % count;
        _ = ShowPhoto(source, null);
    }

    private async Task ShowPhoto(Selection source, string[]? scope)
    {
        if (scope == null) ResetPhoto("正在读取预览…");
        else ClearPreview("正在读取预览…");
        int? page = previewPosition;
        using var current = new CancellationTokenSource();
        preview = current;
        try
        {
            // 快速切换时只为最后一次请求解码。翻页复用同一目录范围，避免每次都筛选整个图库。
            await Task.Delay(100, current.Token);
            var filtered = scope == null ? source : await Task.Run(() => PackJobs.Filter(source, scope), current.Token);
            current.Token.ThrowIfCancellationRequested();
            int count = filtered.Files.Count;
            if (count == 0)
            {
                EmptyText.Text = "此目录没有可预览的图片";
                return;
            }
            previewSource = filtered;
            var compression = SelectedCompression;
            // 已进入原生 Crunch 的调用不能即时取消，等待其返回再编码最新请求。
            await previewWorker.WaitAsync(current.Token);
            PhotoPair? photo;
            try
            {
                photo = await Task.Run(() => PhotoPair.Create(filtered, current.Token, page, compression), current.Token);
            }
            finally { previewWorker.Release(); }
            if (current.IsCancellationRequested || preview != current) return;
            int position = photo?.Position ?? page ?? 0;
            previewPosition = position;
            var item = filtered.Files[position];
            PreviewFile.Text = Path.GetFileName(item.Path);
            PreviewFile.ToolTip = item.Source(filtered.Root);
            PreviewPages.Visibility = Visibility.Visible;
            PreviewPages.IsEnabled = count > 1;
            PageNumber.Text = $"{position + 1} / {count}";
            if (photo == null)
            {
                EmptyText.Text = "无法预览，请检查原图是否存在且可读取";
                return;
            }
            pair = photo;
            PreviewCodec.Text = photo.CodecName;
            EmptyText.Visibility = Visibility.Collapsed;
            // WIC 保留原图的 DPI，纹理预览是 96 DPI。用相同像素画布对齐半透明边缘。
            Before.Width = After.Width = photo.Original.PixelWidth;
            Before.Height = After.Height = photo.Original.PixelHeight;
            Before.Source = photo.Original;
            After.Source = photo.Converted;
            Samples.Visibility = CompareButton.Visibility = Visibility.Visible;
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
