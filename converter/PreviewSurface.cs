using System.Windows;
using System.Windows.Controls;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private CancellationTokenSource? preview;
    private PhotoPair? pair;

    private void ClearPreview(string message)
    {
        preview?.Cancel();
        pair = null;
        Before.Source = After.Source = null;
        PreviewPanel.Visibility = Visibility.Collapsed;
        EmptyText.Text = message;
        EmptyText.Visibility = Visibility.Visible;
    }

    private async Task ShowPhoto(int position = 0)
    {
        preview?.Cancel();
        var input = filtered!;
        using var current = new CancellationTokenSource();
        preview = current;
        if (pair == null) EmptyText.Text = "正在读取预览…";
        try
        {
            var photo = await Task.Run(() => input.Gallery != null
                ? input.Gallery.Read(position) : PhotoPair.Create(input, current.Token, position));
            if (current.IsCancellationRequested || preview != current || input != filtered) return;
            if (photo == null)
            {
                ClearPreview("暂无可用预览");
                return;
            }
            pair = photo;
            EmptyText.Visibility = Visibility.Collapsed;
            Before.Source = photo.Original;
            After.Source = photo.LibraryOnly ? null : photo.Converted;
            After.Visibility = RightLabel.Visibility = photo.LibraryOnly ? Visibility.Collapsed : Visibility.Visible;
            Grid.SetColumnSpan(Before, photo.LibraryOnly ? 3 : 1);
            Grid.SetColumnSpan(LeftLabel, photo.LibraryOnly ? 3 : 1);
            Before.MaxWidth = 118;
            LeftLabel.Text = photo.LibraryOnly ? "本机图库" : "原图";
            CompareButton.Content = photo.LibraryOnly ? "查看原尺寸" : "查看原尺寸对照";
            PreviewPanel.ToolTip = photo.Path;
            Reveal(PreviewPanel);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (current != preview) return;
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
