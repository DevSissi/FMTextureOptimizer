#nullable disable
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace FMTextureOptimizer;

// 所有整数用小端序，字符串用 BinaryWriter 的 UTF-8 字节数前缀。各表序号从零起算。
// 头部之后依次为连续的独立 Zstd 帧、帧表、图像表、配置表和有序映射表。
internal static class BinFormat
{
    internal const int HeaderSize = 56;
    internal const int Version = 2;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void ValidatePath(string path)
    {
        if (string.IsNullOrEmpty(path)) throw new InvalidDataException("Missing relative path.");
        int start = 0;
        for (int i = 0; i <= path.Length; i++)
        {
            if (i == path.Length || path[i] == '/')
            {
                var part = path.AsSpan(start, i - start).TrimEnd(' ');
                if (part.IsEmpty || part is "." or "..")
                    throw new InvalidDataException("Invalid relative path segment.");
                start = i + 1;
            }
            else if (path[i] is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(path[i]))
                throw new InvalidDataException("Invalid character in relative path.");
        }
    }

    internal static void Validate(BinFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || ((frame.Width | frame.Height) & 3) != 0 ||
            (long)frame.Width * frame.Height > int.MaxValue / 4 || frame.Length <= 0 || frame.Length > Array.MaxLength)
            throw new InvalidDataException("Invalid BC3 frame dimensions or length.");
    }

    private static void ValidateStamp(long size, long ticks)
    {
        if (size < 0 || ticks < 0 || ticks > DateTime.MaxValue.Ticks || (size == 0 && ticks != 0))
            throw new InvalidDataException("Invalid original file stamp.");
    }

    internal static void Validate(BinImage image, int frameCount)
    {
        ValidatePath(image.Path);
        ValidateStamp(image.SourceSize, image.ModifiedUtc);
        if (!TextureMappings.IsImage(image.Path) || (uint)image.Frame >= (uint)frameCount ||
            image.Portrait > PortraitKind.Cutout || image.SourceHash is { Length: not 32 })
            throw new InvalidDataException("Invalid image record.");
    }

    internal static void Validate(BinConfig config)
    {
        ValidatePath(config.Path);
        ValidateStamp(config.SourceSize, config.ModifiedUtc);
        if (!config.Path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid configuration path.");
    }

    internal static void Validate(BinMapping map, int imageCount, int configCount)
    {
        if ((uint)map.Image >= (uint)imageCount || (uint)map.Config >= (uint)configCount ||
            string.IsNullOrWhiteSpace(map.Target) || !ValidText(map.Target) ||
            !ValidText(map.Resource.Kind) || !ValidText(map.Resource.Id) ||
            !ValidText(map.Resource.Variant) || !ValidText(map.Resource.GameKey))
            throw new InvalidDataException("Invalid resource mapping.");
    }

    private static bool ValidText(string text)
    {
        if (text == null) return false;
        foreach (char c in text)
            if (char.IsControl(c)) return false;
        return true;
    }

    // CRC-32C 使用 Castagnoli 反射多项式，参见 RFC 3720 附录 B.4。
    // 旧 CPU 和不足一个机器字的尾部走同一张表，文件不会依赖写入端的指令集。
    private static readonly uint[] Table = CreateTable();

    private static uint[] CreateTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) == 0 ? 0 : 0x82F63B78u);
            table[i] = value;
        }
        return table;
    }

    internal static uint Checksum(ReadOnlySpan<byte> bytes, uint previous = 0)
    {
        uint crc = ~previous;
        if (Sse42.X64.IsSupported)
        {
            ulong wide = crc;
            while (bytes.Length >= 8)
            {
                wide = Sse42.X64.Crc32(wide, BinaryPrimitives.ReadUInt64LittleEndian(bytes));
                bytes = bytes[8..];
            }
            crc = (uint)wide;
        }
        foreach (byte b in bytes) crc = Table[(byte)(crc ^ b)] ^ (crc >> 8);
        return ~crc;
    }

    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint ZSTD_findFrameCompressedSize(ref byte source, nuint length);

    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint ZSTD_decompress([Out] byte[] output, nuint capacity, ref byte source, nuint length);

    /// <summary>完整解压一张纹理，复用调用者的缓冲区。压缩数据必须恰好包含一个独立帧。</summary>
    internal static void VerifyFrame(BinFrame frame, ReadOnlySpan<byte> compressed, ref byte[] decoded)
    {
        Validate(frame);
        // ZSTD_decompress 允许串联帧，单看总解压长度无法识别拼接或附加的空帧。
        if (compressed.Length != frame.Length ||
            ZSTD_findFrameCompressedSize(ref MemoryMarshal.GetReference(compressed), (nuint)frame.Length) != (nuint)frame.Length)
            throw new InvalidDataException("Expected exactly one Zstd frame.");
        int expected = checked((int)BinFrame.ChainBytes(frame.Width, frame.Height));
        if (decoded.Length < expected) decoded = GC.AllocateUninitializedArray<byte>(expected);
        if (ZSTD_decompress(decoded, (nuint)expected, ref MemoryMarshal.GetReference(compressed), (nuint)frame.Length) != (nuint)expected)
            throw new InvalidDataException("Invalid Zstd frame or BC3 mip chain length.");
    }
}
