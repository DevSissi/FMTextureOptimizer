#nullable disable
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace FMTextureOptimizer;

/// <summary>只加载 BIN 索引。每次读取使用独立的文件偏移和调用者提供的缓冲区，允许并行读帧。</summary>
internal sealed class BinFile : IBinSource
{
    private enum ReadMode { Summary, Verification, Originals, Full }

    private readonly FileStream file;
    private readonly BinHeader header;
    private readonly FrameCodec? singleCodec;
    private readonly BinMapping[] mappings;
    public string FilePath => file.Name;
    public IReadOnlyList<BinFrame> Frames { get; }
    public IReadOnlyList<BinImage> Images { get; }
    public IReadOnlyList<BinConfig> Configs { get; }
    public IReadOnlyList<BinMapping> Mappings => mappings ?? throw new InvalidOperationException("Mappings were not retained.");

    internal static BinFile Open(string path) => Open(path, ReadMode.Full, CancellationToken.None);

    /// <summary>核对原件时仍校验全部映射，但不保留映射表，不能通过 Mappings 取回。</summary>
    internal static BinFile OpenForOriginals(string path, CancellationToken token) => Open(path, ReadMode.Originals, token);

    /// <summary>校验索引时顺带汇总纹理格式，混合编码返回 null，无需保留帧表或解压图片。</summary>
    internal static (BinHeader Header, FrameCodec? SingleCodec) Inspect(string path, CancellationToken token)
    {
        using var source = Open(path, ReadMode.Summary, token);
        return (source.header, source.singleCodec);
    }

    /// <summary>校验完整索引和全部纹理。回读每一帧时只需保留帧表。</summary>
    internal static (int Count, long Bytes) VerifyContents(string path, CancellationToken token, Action<int, int> progress)
    {
        using var source = Open(path, ReadMode.Verification, token);
        source.Verify(token, progress);
        return (source.header.Images, source.file.Length);
    }

    private static BinFile Open(string path, ReadMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1,
            FileOptions.RandomAccess);
        try { return new BinFile(source, mode, token); }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private BinFile(FileStream file, ReadMode mode, CancellationToken token)
    {
        this.file = file;
        Span<byte> data = stackalloc byte[BinFormat.HeaderSize];
        ReadExactly(file.SafeFileHandle, data, 0);
        header = BinHeader.Read(data, file.Length);
        file.Position = header.IndexOffset;
        var index = new BinIndex(file);
        using var reader = new BinaryReader(new BufferedStream(index, BinIndex.BufferSize), BinFormat.Utf8);

        var frames = mode == ReadMode.Summary ? null : new BinFrame[header.Frames];
        long offset = BinFormat.HeaderSize;
        for (int i = 0; i < header.Frames; i++)
        {
            token.ThrowIfCancellationRequested();
            var frame = new BinFrame(reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32(),
                reader.ReadInt32(), reader.ReadUInt32());
            int mips = reader.ReadByte();
            if (header.HasFrameCodec) frame = frame with { Codec = (FrameCodec)reader.ReadByte() };
            BinFormat.Validate(frame);
            if (frame.Offset != offset || frame.Length > header.IndexOffset - offset || mips != frame.MipCount)
                throw new InvalidDataException("Invalid frame offset, length or mip count.");
            offset += frame.Length;
            if (frames != null) frames[i] = frame;
            else if (i == 0) singleCodec = frame.Codec;
            else if (singleCodec != frame.Codec) singleCodec = null;
        }
        if (offset != header.IndexOffset) throw new InvalidDataException("Unindexed texture data.");
        Frames = frames;

        var used = new bool[header.Frames];
        bool originals = mode is ReadMode.Originals or ReadMode.Full;
        var images = originals ? new BinImage[header.Images] : null;
        for (int i = 0; i < header.Images; i++)
        {
            token.ThrowIfCancellationRequested();
            var image = new BinImage(reader.ReadString(), reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt64(),
                (PortraitKind)reader.ReadByte(), ReadFlag(reader) ? reader.ReadBytes(32) : null);
            BinFormat.Validate(image, header.Frames);
            used[image.Frame] = true;
            if (images != null) images[i] = image;
        }
        if (Array.IndexOf(used, false) >= 0) throw new InvalidDataException("Unreferenced texture frame.");
        Images = images;

        var configs = originals ? new BinConfig[header.Configs] : null;
        for (int i = 0; i < header.Configs; i++)
        {
            token.ThrowIfCancellationRequested();
            var config = new BinConfig(reader.ReadString(), reader.ReadInt64(), reader.ReadInt64(), ReadFlag(reader));
            BinFormat.Validate(config);
            if (configs != null) configs[i] = config;
        }
        Configs = configs;

        // 同一类型和款式常出现数万次。只在当前图包复用这些短串，不把路径和编号放进全局驻留池。
        var labels = mode == ReadMode.Full ? new HashSet<string>(StringComparer.Ordinal) : null;
        string Label()
        {
            string value = reader.ReadString();
            if (labels == null) return value;
            if (labels.TryGetValue(value, out string existing)) return existing;
            labels.Add(value);
            return value;
        }
        mappings = mode == ReadMode.Full ? new BinMapping[header.Mappings] : null;
        for (int i = 0; i < header.Mappings; i++)
        {
            token.ThrowIfCancellationRequested();
            var map = new BinMapping(reader.ReadInt32(), reader.ReadInt32(), reader.ReadString(),
                new ResourceId(Label(), reader.ReadString(), Label(), reader.ReadString()));
            BinFormat.Validate(map, header.Images, header.Configs);
            if (mappings != null) mappings[i] = map;
        }
        if (reader.BaseStream.ReadByte() != -1 || index.Bytes != header.IndexLength || index.Checksum != header.IndexChecksum)
            throw new InvalidDataException("Invalid texture index length or checksum.");
    }

    private static bool ReadFlag(BinaryReader reader) => reader.ReadByte() switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("Invalid texture index flag.")
    };

    internal static void ReadExactly(SafeFileHandle handle, Span<byte> destination, long offset)
    {
        while (!destination.IsEmpty)
        {
            int read = RandomAccess.Read(handle, destination, offset);
            if (read == 0) throw new EndOfStreamException("Truncated texture pack.");
            destination = destination[read..];
            offset += read;
        }
    }

    /// <summary>仅读取指定帧并校验其压缩字节。缓冲区超出帧长度的部分保持不变。</summary>
    public void ReadFrame(int index, Span<byte> destination)
    {
        var frame = Frames[index];
        var bytes = destination[..frame.Length];
        ReadExactly(file.SafeFileHandle, bytes, frame.Offset);
        if (BinFormat.Checksum(bytes) != frame.Checksum)
            throw new InvalidDataException($"Texture checksum mismatch at frame {index}.");
    }

    public void Dispose() => file.Dispose();
}

internal static class BinVerification
{
    /// <summary>每个独立帧只解压一次。进度参数为已验证帧数和总帧数。</summary>
    internal static void Verify(this IBinSource source, CancellationToken token, Action<int, int> progress = null)
    {
        byte[] compressed = Array.Empty<byte>(), decoded = Array.Empty<byte>();
        var frames = source.Frames;
        for (int i = 0; i < frames.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var frame = frames[i];
            if (compressed.Length < frame.Length) compressed = GC.AllocateUninitializedArray<byte>(frame.Length);
            source.ReadFrame(i, compressed);
            BinFormat.VerifyFrame(frame, compressed.AsSpan(0, frame.Length), ref decoded);
            progress?.Invoke(i + 1, frames.Count);
        }
    }
}
