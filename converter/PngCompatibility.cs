using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace FMTextureOptimizer.Converter;

internal static class PngCompatibility
{
    private static readonly uint[] CrcLookup = MakeTable();

    internal static bool HasSignature(byte[] bytes)
    {
        ReadOnlySpan<byte> marker = [137, 80, 78, 71, 13, 10, 26, 10];
        return bytes.Length >= 33 && bytes.AsSpan(0, 8).SequenceEqual(marker);
    }

    // WIC 有时会用空白帧替代损坏的 PNG 并报告成功，需先检查影响像素的关键块。
    internal static bool Validate(byte[] data)
    {
        int idat = -1, end = -1, pos = 8, streams = 0;
        bool finished = false;
        while (pos <= data.Length - 12)
        {
            uint count = Read(data, pos);
            if (count > data.Length - pos - 12) throw new BadImageException("Truncated PNG chunk.");
            int next = pos + 12 + (int)count;
            var type = data.AsSpan(pos + 4, 4);
            if (pos == 8 && (count != 13 || !type.SequenceEqual("IHDR"u8)))
                throw new BadImageException("Invalid PNG header.");
            if (((type[0] & 32) == 0 || type.SequenceEqual("tRNS"u8)) &&
                Crc(data.AsSpan(pos + 4, (int)count + 4)) != Read(data, next - 4))
                throw new BadImageException("PNG chunk checksum mismatch.");
            if (type.SequenceEqual("IDAT"u8))
            {
                streams++;
                idat = pos + 8;
                end = next - 4;
            }
            pos = next;
            if (type.SequenceEqual("IEND"u8))
            {
                finished = count == 0;
                break;
            }
        }
        if (!finished || streams == 0) throw new BadImageException("Incomplete PNG stream.");
        // 部分旧图将 Adler-32 高位的零写成了模数 65521。只修正内存副本，不改动像素压缩流。
        if (data[24] != 8 || data[25] != 6 || data[28] != 0 || streams != 1 ||
            end - idat < 6 || Read(data, end - 4) >> 16 != 65521) return false;
        for (int i = 8; i < pos;)
        {
            int size = (int)Read(data, i);
            if (Crc(data.AsSpan(i + 4, size + 4)) != Read(data, i + size + 8))
                throw new BadImageException("PNG chunk checksum mismatch.");
            i += size + 12;
        }

        uint width = Read(data, 16), height = Read(data, 20);
        if (width == 0 || height == 0 || width > int.MaxValue / 4 ||
            (width * 4L + 1) * height > Array.MaxLength)
            throw new BadImageException("Invalid PNG dimensions.");
        data[end - 4] = data[end - 3] = 0;
        try
        {
            // ZLibStream 同时验证规范化后的校验值，防止接受真正的压缩流损坏。
            using var compressed = new MemoryStream(data, idat, end - idat, false);
            using var pixels = new ZLibStream(compressed, System.IO.Compression.CompressionMode.Decompress);
            byte[] row = new byte[width * 4 + 1];
            for (int y = 0; y < height; y++)
            {
                pixels.ReadExactly(row);
                if (row[0] > 4) throw new BadImageException("Invalid PNG filter.");
            }
            if (pixels.ReadByte() != -1) throw new BadImageException("Unexpected PNG scanline count.");
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
        {
            throw new BadImageException("Invalid IDAT payload.", ex);
        }
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(end, 4), Crc(data.AsSpan(idat - 4, end - idat + 4)));
        return true;
    }

    private static uint Read(byte[] data, int pos) =>
        BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));

    // PNG 分块 CRC 定义见 https://www.w3.org/TR/png-3/#5CRC-algorithm 。
    private static uint[] MakeTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < table.Length; n++)
        {
            uint crc = n;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
            table[n] = crc;
        }
        return table;
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in data) crc = CrcLookup[(crc ^ b) & 255] ^ (crc >> 8);
        return ~crc;
    }
}
