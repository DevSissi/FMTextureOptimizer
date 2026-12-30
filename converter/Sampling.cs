using System.Diagnostics;
using System.IO;

namespace FMTextureOptimizer.Converter;

internal record SampleResult(long Bytes, double DecodeMs);
internal record VolumeEstimate(double Performance, double Space, bool HasSpeedReference);

// 两种模式使用相同的样本和权重。Count 和 SourceBytes 仅统计有可用样本的组。
internal record SampleReport(int Samples, int Count, long SourceBytes, SampleResult Performance,
    SampleResult Space, double OriginalMs, int SpaceFallbacks = 0);

internal static class Sampling
{
    // 仅看各组代表图的文件头。纹理数据的参考字节数按顶层像素归一化，已包含完整 mip 链。
    internal static VolumeEstimate? Estimate(Selection input, CancellationToken token)
    {
        double performance = 0, space = 0;
        bool hasSpeedReference = true;
        foreach (var (item, count, _) in Representatives(input, token))
        {
            token.ThrowIfCancellationRequested();
            using var file = File.OpenRead(item.Source(input.Root));
            byte[] header = new byte[Math.Min(file.Length, 64 * 1024)];
            file.ReadExactly(header);
            var (width, height) = PortraitEncoder.Dimensions(header, file.Length);
            if (width <= 0 || height <= 0 || (long)width * height > Array.MaxLength / 4) return null;

            // 1600×900 球场 JPG 和 300² 透明奖杯的两档实测字节数除以顶层像素数。
            // 同规格的素材仍有差异，只显示增减方向，不能用来预留磁盘空间。
            bool photo = header is [0xff, 0xd8, 0xff, ..];
            hasSpeedReference &= photo ? width >= 1200 && height >= 720 :
                PngCompatibility.HasSignature(header) && width >= 300 && height >= 300;
            double pixels = (double)((width + 3) & ~3) * ((height + 3) & ~3) * count;
            double fast = pixels * (photo ? .45 : .32);
            performance += fast;
            space += PortraitEncoder.UsesCrunch(CompressionMode.Space, width, height)
                ? pixels * (photo ? .20 : .26) : fast;
        }
        return new(performance, space, hasSpeedReference);
    }

    // Group 是图片直属目录，避免父目录的汇总数与子目录重复计入。挑样只用扫描信息。
    internal static (Input Item, int Count, long Bytes)[] Representatives(Selection input, CancellationToken token)
    {
        var groups = input.Files.GroupBy(item =>
        {
            token.ThrowIfCancellationRequested();
            return (item.Group, Path.GetExtension(item.Path).ToUpperInvariant());
        });
        var samples = new List<(Input, int, long)>();
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            long bytes = group.Sum(item => item.Size);
            int count = group.Count();
            double mean = (double)bytes / count;
            samples.Add((group.MinBy(item => Math.Abs(item.Size - mean))!, count, bytes));
        }
        return samples.ToArray();
    }

    internal static SampleReport Test(Selection input, CancellationToken token,
        IProgress<(int Done, int Total, string Path)> progress)
    {
        var groups = Representatives(input, token);
        int samples = 0, covered = 0, fallbacks = 0;
        long source = 0, performanceBytes = 0, spaceBytes = 0;
        double originalMs = 0, performanceMs = 0, spaceMs = 0;
        for (int i = 0; i < groups.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var (item, count, bytes) = groups[i];
            progress.Report((i, groups.Length, item.Path));
            var work = new ImageWork(item, input.Root, i);
            if (work.Bytes is not { } data) continue;
            try
            {
                var performance = MeasureTexture(data, CompressionMode.Performance, token);
                // 大图超出 Crunch 上限时两种模式走相同的编码路径，只编码一次。
                var space = PortraitEncoder.UsesCrunch(CompressionMode.Space, performance.Frame.Width, performance.Frame.Height)
                    ? MeasureTexture(data, CompressionMode.Space, token) : performance;
                double original = MeasureOriginal(data, token);
                samples++;
                if (!space.Frame.IsCrunch) fallbacks++;
                covered += count;
                source += bytes;
                performanceBytes += (long)performance.Frame.Length * count;
                spaceBytes += (long)space.Frame.Length * count;
                performanceMs += performance.DecodeMs * count;
                spaceMs += space.DecodeMs * count;
                originalMs += original * count;
            }
            catch (BadImageException)
            {
                // 代表图解码失败时，整组不计入对照，界面按覆盖张数提示。
            }
        }
        token.ThrowIfCancellationRequested();
        progress.Report((groups.Length, groups.Length, ""));
        double Average(double total) => covered == 0 ? 0 : total / covered;
        return new(samples, covered, source, new(performanceBytes, Average(performanceMs)),
            new(spaceBytes, Average(spaceMs)), Average(originalMs), fallbacks);
    }

    private static (BinFrame Frame, double DecodeMs) MeasureTexture(byte[] data, CompressionMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var encoded = new PortraitEncoder().Encode(data, token, out _, mode: mode);
        var frame = encoded.Frame;
        var buffer = GC.AllocateUninitializedArray<byte>(frame.DecodedBytes);
        double ms = Median(() => FrameDecoder.Decode(frame, encoded.Payload, buffer), token);
        return (frame, ms);
    }

    private static double MeasureOriginal(byte[] data, CancellationToken token)
    {
        byte[]? buffer = null;
        return Median(() =>
        {
            var image = PortraitEncoder.ReadSource(data, out _);
            int stride = image.PixelWidth * 4;
            buffer ??= GC.AllocateUninitializedArray<byte>(stride * image.PixelHeight);
            image.CopyPixels(buffer, stride, 0);
        }, token);
    }

    // 首次解码只预热。两边均从内存读取，排除磁盘、编码和分配目标缓冲的时间。
    private static double Median(Action decode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        decode();
        Span<long> ticks = stackalloc long[3];
        for (int i = 0; i < ticks.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            decode();
            ticks[i] = Stopwatch.GetTimestamp() - start;
        }
        ticks.Sort();
        return ticks[1] * 1000.0 / Stopwatch.Frequency;
    }
}
