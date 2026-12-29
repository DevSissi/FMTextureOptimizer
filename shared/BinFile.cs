#nullable disable
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace FMTextureOptimizer;

/// <summary>只加载 BIN 索引。每次读取使用独立的文件偏移和调用者提供的缓冲区，允许并行读帧。</summary>
internal sealed class BinFile : IBinSource
{
    private readonly FileStream file;
    public string FilePath => file.Name;
    public IReadOnlyList<BinFrame> Frames { get; }
    public IReadOnlyList<BinImage> Images { get; }
    public IReadOnlyList<BinConfig> Configs { get; }
    public IReadOnlyList<BinMapping> Mappings { get; }

    internal static BinFile Open(string path)
    {
        var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1,
            FileOptions.RandomAccess);
        try { return new BinFile(source); }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private BinFile(FileStream file)
    {
        this.file = file;
        Span<byte> data = stackalloc byte[BinFormat.HeaderSize];
        ReadExactly(file.SafeFileHandle, data, 0);
        var header = BinHeader.Read(data, file.Length);
        file.Position = header.IndexOffset;
        var index = new BinIndex(file);
        using var reader = new BinaryReader(new BufferedStream(index, BinIndex.BufferSize), BinFormat.Utf8);

        var frames = new BinFrame[header.Frames];
        long offset = BinFormat.HeaderSize;
        for (int i = 0; i < frames.Length; i++)
        {
            var frame = new BinFrame(reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32(),
                reader.ReadInt32(), reader.ReadUInt32());
            BinFormat.Validate(frame);
            if (frame.Offset != offset || frame.Length > header.IndexOffset - offset || reader.ReadByte() != frame.MipCount)
                throw new InvalidDataException("Invalid frame offset, length or mip count.");
            offset += frame.Length;
            frames[i] = frame;
        }
        if (offset != header.IndexOffset) throw new InvalidDataException("Unindexed texture data.");
        Frames = frames;

        var used = new bool[frames.Length];
        var images = new BinImage[header.Images];
        for (int i = 0; i < images.Length; i++)
        {
            var image = new BinImage(reader.ReadString(), reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt64(),
                (PortraitKind)reader.ReadByte(), ReadFlag(reader) ? reader.ReadBytes(32) : null);
            BinFormat.Validate(image, frames.Length);
            used[image.Frame] = true;
            images[i] = image;
        }
        if (Array.IndexOf(used, false) >= 0) throw new InvalidDataException("Unreferenced texture frame.");
        Images = images;

        var configs = new BinConfig[header.Configs];
        for (int i = 0; i < configs.Length; i++)
        {
            var config = new BinConfig(reader.ReadString(), reader.ReadInt64(), reader.ReadInt64(), ReadFlag(reader));
            BinFormat.Validate(config);
            configs[i] = config;
        }
        Configs = configs;

        // 同一类型和款式常出现数万次。只在当前图包复用这些短串，不把路径和编号放进全局驻留池。
        var labels = new HashSet<string>(StringComparer.Ordinal);
        string Label()
        {
            string value = reader.ReadString();
            if (labels.TryGetValue(value, out string existing)) return existing;
            labels.Add(value);
            return value;
        }
        var mappings = new BinMapping[header.Mappings];
        for (int i = 0; i < mappings.Length; i++)
        {
            var map = new BinMapping(reader.ReadInt32(), reader.ReadInt32(), reader.ReadString(),
                new ResourceId(Label(), reader.ReadString(), Label(), reader.ReadString()));
            BinFormat.Validate(map, images.Length, configs.Length);
            mappings[i] = map;
        }
        Mappings = mappings;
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
