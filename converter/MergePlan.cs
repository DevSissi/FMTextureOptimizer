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
    internal void Write(string newFile, CancellationToken token, Action<int, int>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var portraits = Mappings.Where(m => ResourceKeys.IsPortrait(m.Resource))
            .Select(m => m.Image)
            .Where(i => images[i].Portrait == PortraitKind.Unknown && frames[images[i].Frame].Info.Checksum == 0)
            .Distinct().ToLookup(i => images[i].Frame);
        using var writer = new BinWriter(newFile);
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
                    var data = decoded.AsSpan(0, checked((int)BinFrame.ChainBytes(info.Width, info.Height)));
                    var kind = PortraitClassifier.Classify(data, info.Width, info.Height, images[image].Path);
                    images[image] = images[image] with { Portrait = kind };
                }
            }
            writer.AddFrame(info.Width, info.Height, compressed);
            progress?.Invoke(i + 1, frames.Count);
        }
        token.ThrowIfCancellationRequested();
        writer.Complete(images, Configs, Mappings);
    }
}
