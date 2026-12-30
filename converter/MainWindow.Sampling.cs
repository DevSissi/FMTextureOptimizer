using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FMTextureOptimizer.Converter;

public partial class MainWindow
{
    private CompressionMode SelectedCompression => SpaceMode.IsChecked == true
        ? CompressionMode.Space : CompressionMode.Performance;

    private CancellationTokenSource? estimating;
    private VolumeEstimate? reference;
    private SampleReport? tested;
    private int selectedCount;

    private void CompressionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || updating) return;
        ShowEstimate();
        RefreshCompressionPreview();
    }

    // 只有原件或勾选范围发生变化才作废结果。预览翻页、编辑文件名和切换压缩模式不触发测试。
    private async void RefreshEstimate()
    {
        estimating?.Cancel();
        tested = null;
        reference = null;
        SampleButton.Content = "抽样测试";
        if (selection is not { } source || folders.Length == 0)
        {
            ShowEstimate();
            return;
        }
        var scope = folders;
        using var current = new CancellationTokenSource();
        estimating = current;
        ShowEstimate();
        try
        {
            await Task.Delay(140, current.Token);
            var estimate = await Task.Run(() => Sampling.Estimate(PackJobs.Filter(source, scope), current.Token), current.Token);
            if (!current.IsCancellationRequested) reference = estimate;
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageException
            or DllNotFoundException or BadImageFormatException or OutOfMemoryException)
        {
            // 参考值缺失不妨碍转换。用户仍可执行抽样，获得可读样本的实测结果。
            System.Diagnostics.Debug.WriteLine($"Estimate unavailable: {error.Message}");
        }
        finally
        {
            if (estimating == current)
            {
                estimating = null;
                if (!closing) ShowEstimate();
            }
        }
    }

    private void ShowEstimate()
    {
        if (managing) return;
        bool space = SelectedCompression == CompressionMode.Space;
        var report = tested;
        var result = space ? report?.Space : report?.Performance;
        double? bytes = result?.Bytes ?? (space ? reference?.Space : reference?.Performance);
        var source = report?.SourceBytes ?? chosenBytes;
        string label = mode == JobMode.Append ? "新图体积" : "体积";
        string text = "", hint = "", color = "Secondary";
        if (folders.Length > 0)
        {
            if (bytes != null && source > 0)
            {
                text = label + (bytes < source ? "预计减少" : bytes > source ? "预计增加" : "预计不变");
                color = bytes < source ? "Success" : bytes > source ? "Warning" : "Secondary";
                if (result != null)
                    hint = result.DecodeMs < report!.OriginalMs ? "抽样解码更快" : "抽样解码未加快";
                else hint = reference!.HasSpeedReference ? "解码预计加快" : "解码速度可抽测";
            }
            else text = estimating == null ? "可抽样查看" : "正在估算…";
        }
        Estimate.Text = text;
        Estimate.SetResourceReference(TextBlock.ForegroundProperty, color);
        DecodeHint.Text = hint;
        DecodeHint.Visibility = Visible(hint.Length > 0);
        EstimatePanel.ToolTip = (result == null ? "按代表图的尺寸和同类图片的参考数据估算。" : "依据本次抽样结果估算。")
            + "仅比较所选原图和转换后的纹理，不含原有包、索引和去重。解码趋势不代表游戏加载时间。";
    }

    private async void SampleImages(object sender, RoutedEventArgs e)
    {
        if (selection is not { } source || folders.Length == 0) return;
        var scope = folders;
        bool run = tested == null;
        while (!closing)
        {
            if (run)
            {
                SampleReport? report = null;
                await Run("正在抽样测试", async (token, _) =>
                {
                    var progress = new Progress<(int Done, int Total, string Path)>(p =>
                    {
                        if (token.IsCancellationRequested || active?.Token != token || p.Done == p.Total) return;
                        State("正在抽样测试", p.Path, $"{p.Done + 1:N0} / {p.Total:N0}", 100.0 * p.Done / p.Total, busy: true);
                    });
                    // 等正在编码的预览完成，避免同时运行 Crunch 干扰计时或增加峰值内存。
                    await previewWorker.WaitAsync(token);
                    try
                    {
                        var subset = await Task.Run(() => PackJobs.Filter(source, scope), token);
                        selectedCount = subset.Files.Count;
                        var measured = await Task.Run(() => Sampling.Test(subset, token, progress), token);
                        token.ThrowIfCancellationRequested();
                        report = measured;
                    }
                    finally { previewWorker.Release(); }
                    State("");
                });
                if (report == null || closing) return;
                if (report.Count == 0)
                {
                    State("没有可用的样本", "请检查原图是否可读，重新扫描后再试。", error: true);
                    return;
                }
                tested = report;
                SampleButton.Content = "查看结果";
                ShowEstimate();
            }
            var sample = tested!;
            string body = $"实测 {sample.Samples:N0} 张，覆盖 {sample.Count:N0} 张原图。";
            if (selectedCount > sample.Count) body += $"另有 {selectedCount - sample.Count:N0} 张未纳入估算。";
            if (sample.SpaceFallbacks > 0) body += $"空间优先中有 {sample.SpaceFallbacks:N0} 张样本沿用 Zstd。";
            if (mode == JobMode.Append) body += "只估算选中的新图，不含已有 BIN。";
            SampleRows.ItemsSource = SampleRowsFor(sample);
            run = await Ask("抽样结果", body, "重新测试", editor: SampleTable);
            if (!run) return;
        }
    }

    private static object[] SampleRowsFor(SampleReport report)
    {
        object Row(string label, SampleResult? result)
        {
            double time = result?.DecodeMs ?? report.OriginalMs;
            long bytes = result?.Bytes ?? report.SourceBytes;
            double ratio = bytes / (double)report.SourceBytes - 1;
            return new
            {
                Label = label, Volume = Size(bytes),
                Change = result == null ? "—" : ratio.ToString("+0.0%;-0.0%;0%"),
                Smaller = ratio == 0 ? (bool?)null : ratio < 0,
                Time = $"{time:0.###} ms",
                Speed = time > 0 ? $"速度 {report.OriginalMs / time:0.##}×" : "",
                SpeedVisibility = Visible(result != null && time > 0)
            };
        }
        return [Row("原图", null), Row("性能优先", report.Performance), Row("空间优先", report.Space)];
    }
}
