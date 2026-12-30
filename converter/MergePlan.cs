using System.Diagnostics;

namespace FMTextureOptimizer.Converter;

internal sealed class MergePlan
{
    private readonly List<MergeFrame> frames;
    private readonly List<BinImage> images;
    internal IReadOnlyList<BinImage> Images => images;
    internal IReadOnlyList<BinConfig> Configs { get; }
    internal IReadOnlyList<BinMapping> Mappings { get; }
    internal MergeStats Stats { get; }

    internal MergePlan(List<MergeFrame> frames, List<BinImage> images, List<BinConfig> configs,
        List<BinMapping> mappings, MergeStats stats)
    {
        this.frames = frames;
        this.images = images;
        Configs = configs;
        Mappings = mappings;
        Stats = stats;
    }

    /// <summary>写入全新的临时文件，进度按独立帧报告。调用方负责最终校验、发布与失败清理。</summary>
    internal void Write(BinWriter writer, CancellationToken token, IProgress<JobProgress> progress, string destination)
    {
        token.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew();
        var portraits = Mappings.Where(m => ResourceKeys.IsPortrait(m.Resource))
            .Select(m => m.Image)
            .Where(i => images[i].Portrait == PortraitKind.Unknown &&
                frames[images[i].Frame].Info is { Checksum: 0, Codec: FrameCodec.Bc3Zstd })
            .Distinct().ToLookup(i => images[i].Frame);
        byte[] buffer = [], decoded = [];
        for (int i = 0; i < frames.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var frame = frames[i];
            var info = frame.Info;
            var compressed = frame.Read(ref buffer);
            if (info.Checksum == 0)
            {
                // 1.x 没有帧校验值。复用校验解压的 BC3 数据识别头像，写入仍使用原压缩帧。
                BinFormat.VerifyFrame(info, compressed, ref decoded);
                foreach (int image in portraits[i])
                {
                    var data = decoded.AsSpan(0, info.DecodedBytes);
                    var kind = PortraitClassifier.Classify(data, info.Width, info.Height, images[image].Path);
                    images[image] = images[image] with { Portrait = kind };
                }
            }
            writer.AddFrame(info.Width, info.Height, compressed, info.Codec);
            if (i + 1 == frames.Count || clock.ElapsedMilliseconds >= 120)
            {
                progress.Report(new(Phase.Merging, i + 1, frames.Count, destination));
                clock.Restart();
            }
        }
        token.ThrowIfCancellationRequested();
        progress.Report(new(Phase.Indexing, images.Count, 0, destination));
        writer.Complete(images, Configs, Mappings, token);
    }
}
