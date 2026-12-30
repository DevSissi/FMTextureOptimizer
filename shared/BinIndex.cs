#nullable disable
using System.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FMTextureOptimizer;

// 帧写完后才有索引偏移。最后回填文件头，未完成的文件不具备有效标识。
internal readonly record struct BinHeader(long IndexOffset, long IndexLength, int Frames, int Images,
                                          int Configs, int Mappings, uint IndexChecksum, int Version = BinFormat.Version)
{
    private static ReadOnlySpan<byte> Magic => "FMTOBIN\0"u8;
    internal bool HasFrameCodec => Version >= 3;

    private static ReadOnlySpan<byte> CodecTag(int version) => version switch
    {
        2 => "BC3Z"u8,
        BinFormat.Version => "MIXD"u8,
        _ => throw new InvalidDataException("Unsupported FM Texture Optimizer version.")
    };

    // 用户可将任意新包改名为 textures.bin，不能仅凭文件名或旁边的旧索引选用旧版读取器。
    internal static bool MatchesMagic(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (RandomAccess.GetLength(file) < Magic.Length) return false;
        Span<byte> prefix = stackalloc byte[Magic.Length];
        BinFile.ReadExactly(file, prefix, 0);
        return prefix.SequenceEqual(Magic);
    }

    internal void Write(Span<byte> header)
    {
        Magic.CopyTo(header);
        WriteInt32LittleEndian(header[8..], Version);
        CodecTag(Version).CopyTo(header[12..]);
        WriteInt64LittleEndian(header[16..], IndexOffset);
        WriteInt64LittleEndian(header[24..], IndexLength);
        WriteInt32LittleEndian(header[32..], Frames);
        WriteInt32LittleEndian(header[36..], Images);
        WriteInt32LittleEndian(header[40..], Configs);
        WriteInt32LittleEndian(header[44..], Mappings);
        WriteUInt32LittleEndian(header[48..], IndexChecksum);
        WriteUInt32LittleEndian(header[52..], BinFormat.Checksum(header[..52]));
    }

    internal static BinHeader Read(ReadOnlySpan<byte> header, long length)
    {
        int version = ReadInt32LittleEndian(header[8..]);
        if (!header.StartsWith(Magic) || !header[12..].StartsWith(CodecTag(version)) ||
            ReadUInt32LittleEndian(header[52..]) != BinFormat.Checksum(header[..52]))
            throw new InvalidDataException("Unsupported or damaged FM Texture Optimizer header.");
        var result = new BinHeader(ReadInt64LittleEndian(header[16..]), ReadInt64LittleEndian(header[24..]),
            ReadInt32LittleEndian(header[32..]), ReadInt32LittleEndian(header[36..]),
            ReadInt32LittleEndian(header[40..]), ReadInt32LittleEndian(header[44..]), ReadUInt32LittleEndian(header[48..]), version);
        // 分配各表前，用每行的定长字段和每个字符串最少一个字节的长度前缀限制计数。
        if (result.Frames < 1 || result.Images < result.Frames || result.Configs < 0 || result.Mappings < 0 ||
            (result.Mappings > 0 && result.Configs == 0) ||
            result.IndexOffset < BinFormat.HeaderSize + (long)result.Frames ||
            result.IndexLength != length - result.IndexOffset ||
            result.IndexLength < result.Frames * (result.HasFrameCodec ? 26L : 25L) +
                                 result.Images * 23L + result.Configs * 18L + result.Mappings * 13L)
            throw new InvalidDataException("Invalid texture index bounds or record counts.");
        return result;
    }
}

// 放在 BufferedStream 下层以整块计数和校验。只包装索引段，不接管外层文件句柄。
internal sealed class BinIndex : Stream
{
    internal const int BufferSize = 128 * 1024;
    private readonly Stream file;
    internal uint Checksum { get; private set; }
    internal long Bytes { get; private set; }

    internal BinIndex(Stream file) => this.file = file;

    public override int Read(byte[] buffer, int offset, int count)
    {
        int read = file.Read(buffer, offset, count);
        Checksum = BinFormat.Checksum(buffer.AsSpan(offset, read), Checksum);
        Bytes += read;
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (file != Stream.Null)
        {
            Checksum = BinFormat.Checksum(buffer.AsSpan(offset, count), Checksum);
            file.Write(buffer, offset, count);
        }
        Bytes += count;
    }

    public override bool CanRead => file.CanRead;
    public override bool CanWrite => file.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => file.Flush();
}
