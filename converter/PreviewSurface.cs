using System.Windows;
using System.Windows.Controls;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private CancellationTokenSource? preview;
    private PhotoPair? pair;
    private double sampleRatio;

    private void ClearPreview(string message)
    {
        preview?.Cancel();
        sampleRatio = 0;
        pair = null;
        Before.Source = After.Source = null;
        PreviewPanel.Visibility = Visibility.Collapsed;
        EmptyText.Text = message;
        EmptyText.Visibility = Visibility.Visible;
        UpdateEstimate();
    }

    private void PreviewSelection(string? preferred = null)
    {
        bool bin = managing || !UsesFolders;
        if (bin && CurrentPack is not { Valid: true, Count: > 0 }) ClearPreview("请选择可预览的图包");
        else if (!bin && folders.Length == 0) ClearPreview(selection == null ? "选择文件夹后预览转换效果" : "勾选目录后预览转换效果");
        else _ = ShowPhoto(bin ? CurrentPack : null, preferred);
    }

    private async Task ShowPhoto(PackInfo? pack, string? preferred)
    {
        ClearPreview("正在读取预览…");
        var source = selection;
        var selected = folders;
        using var current = new CancellationTokenSource();
        preview = current;
        try
        {
            // 快速连续勾选时，只为最终范围解码图片；预览返回前就关闭 BIN，以免妨碍替换。
            await Task.Delay(100, current.Token);
            var (photo, ratio) = await Task.Run(() =>
            {
                if (pack != null)
                {
                    using var input = pack.Open(current.Token);
                    current.Token.ThrowIfCancellationRequested();
                    return (PhotoPair.FromBin(input, 0), 0d);
                }
                var filtered = PackJobs.Filter(source!, selected);
                int start = preferred == null ? 0 : filtered.Files.FindIndex(item =>
                    item.Group == preferred || item.Group + "/." == preferred ||
                    item.Group.StartsWith(preferred + "/", StringComparison.OrdinalIgnoreCase));
                var image = PhotoPair.Create(filtered, current.Token, Math.Max(0, start));
                long bytes = image == null ? 0 : filtered.Files[image.Position].Size;
                return (image, bytes > 0 ? image!.Bytes / (double)bytes : 0d);
            });
            if (current.IsCancellationRequested || preview != current) return;
            if (photo == null)
            {
                ClearPreview("暂无可用预览");
                return;
            }
            pair = photo;
            sampleRatio = ratio;
            EmptyText.Visibility = Visibility.Collapsed;
            Before.Source = photo.Original;
            After.Source = photo.LibraryOnly ? null : photo.Converted;
            After.Visibility = RightLabel.Visibility = Visible(!photo.LibraryOnly);
            Grid.SetColumnSpan(Before, photo.LibraryOnly ? 3 : 1);
            Grid.SetColumnSpan(LeftLabel, photo.LibraryOnly ? 3 : 1);
            LeftLabel.Text = photo.LibraryOnly ? "图包预览" : "原图";
            CompareButton.Content = photo.LibraryOnly ? "查看原尺寸" : "查看原尺寸对照";
            PreviewPanel.ToolTip = photo.Path;
            UpdateEstimate();
            Reveal(PreviewPanel);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (current != preview || current.IsCancellationRequested) return;
            // Windows DDS 解码器仅用于预览，不影响纹理包编码。
            System.Diagnostics.Debug.WriteLine($"Preview unavailable: {error}");
            ClearPreview("无法显示预览");
        }
        finally
        {
            if (preview == current) preview = null;
        }
    }

    private void Compare(object sender, RoutedEventArgs e)
    {
        if (pair != null) new PreviewWindow(this, pair).ShowDialog();
    }
}
