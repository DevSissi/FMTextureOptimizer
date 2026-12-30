#nullable disable
using System.IO;

namespace FMTextureOptimizer;

/// <summary>顺序写入新文件。调用者决定共享哪些帧，并在全包校验后发布或清理临时文件。</summary>
internal sealed class BinWriter : IDisposable
{
    private readonly FileStream file;
    private readonly List<BinFrame> frames = new();

    internal BinWriter(string path)
    {
        file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BinIndex.BufferSize);
        file.Position = BinFormat.HeaderSize;
    }

    /// <summary>原样写入完整 mip 链的压缩帧，返回可供多个图像条目引用的序号。</summary>
    internal int AddFrame(int width, int height, ReadOnlySpan<byte> compressed, FrameCodec codec = FrameCodec.Bc3Zstd)
    {
        var frame = new BinFrame(file.Position, compressed.Length, width, height, BinFormat.Checksum(compressed), codec);
        BinFormat.Validate(frame);
        file.Write(compressed);
        frames.Add(frame);
        return frames.Count - 1;
    }

    /// <summary>写入索引、回填文件头并关闭文件，之后可用 BinFile.Verify 完整核验。</summary>
    internal void Complete(IReadOnlyList<BinImage> images, IReadOnlyList<BinConfig> configs,
        IReadOnlyCollection<BinMapping> mappings, CancellationToken token = default)
    {
        long indexOffset = file.Position;
        var index = WriteIndex(file, frames, images, configs, mappings, token);
        var header = new BinHeader(indexOffset, index.Bytes, frames.Count, images.Count, configs.Count, mappings.Count,
            index.Checksum);
        Span<byte> data = stackalloc byte[BinFormat.HeaderSize];
        header.Write(data);
        file.Position = 0;
        file.Write(data);
        file.Flush(flushToDisk: true);
        file.Dispose();
    }

    /// <summary>按实际序列化规则计算整包字节数。帧表只需提供即将写入的各个独立帧。</summary>
    internal static long EstimateBytes(IReadOnlyList<BinFrame> frames, IReadOnlyList<BinImage> images,
        IReadOnlyList<BinConfig> configs, IReadOnlyList<BinMapping> mappings)
    {
        long bytes = BinFormat.HeaderSize + WriteIndex(Stream.Null, frames, images, configs, mappings).Bytes;
        foreach (var frame in frames) bytes = checked(bytes + frame.Length);
        return bytes;
    }

    private static BinIndex WriteIndex(Stream file, IReadOnlyList<BinFrame> frames, IReadOnlyList<BinImage> images,
        IReadOnlyList<BinConfig> configs, IReadOnlyCollection<BinMapping> mappings, CancellationToken token = default)
    {
        if (frames.Count == 0) throw new InvalidDataException("Empty texture pack.");
        var index = new BinIndex(file);
        using var writer = new BinaryWriter(new BufferedStream(index, BinIndex.BufferSize), BinFormat.Utf8);
        foreach (var frame in frames)
        {
            token.ThrowIfCancellationRequested();
            writer.Write(frame.Offset);
            writer.Write(frame.Length);
            writer.Write(frame.Width);
            writer.Write(frame.Height);
            writer.Write(frame.Checksum);
            writer.Write((byte)frame.MipCount);
            writer.Write((byte)frame.Codec);
        }

        var used = new bool[frames.Count];
        foreach (var image in images)
        {
            token.ThrowIfCancellationRequested();
            BinFormat.Validate(image, frames.Count);
            used[image.Frame] = true;
            writer.Write(image.Path);
            writer.Write(image.Frame);
            writer.Write(image.SourceSize);
            writer.Write(image.ModifiedUtc);
            writer.Write((byte)image.Portrait);
            writer.Write(image.SourceHash != null);
            if (image.SourceHash != null) writer.Write(image.SourceHash);
        }
        if (Array.IndexOf(used, false) >= 0) throw new InvalidDataException("Unreferenced texture frame.");

        foreach (var config in configs)
        {
            token.ThrowIfCancellationRequested();
            BinFormat.Validate(config);
            writer.Write(config.Path);
            writer.Write(config.SourceSize);
            writer.Write(config.ModifiedUtc);
            writer.Write(config.Complete);
        }
        foreach (var map in mappings)
        {
            token.ThrowIfCancellationRequested();
            BinFormat.Validate(map, images.Count, configs.Count);
            writer.Write(map.Image);
            writer.Write(map.Config);
            writer.Write(map.Target);
            writer.Write(map.Resource.Kind);
            writer.Write(map.Resource.Id);
            writer.Write(map.Resource.Variant);
            writer.Write(map.Resource.GameKey);
        }
        return index;
    }

    public void Dispose() => file.Dispose();
}
