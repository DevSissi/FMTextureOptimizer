using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using PixelFormat = BCnEncoder.Encoder.PixelFormat;

namespace FMTextureOptimizer.Converter;

internal readonly record struct EncodedImage(int Width, int Height, byte[] Payload, bool Corrected);

// 每个工作线程持有自己的编码器和可复用缓冲区。BC3 各级都从未压缩的上一级缩小。
internal sealed class PortraitEncoder
{
    private readonly BcEncoder encoder = new(CompressionFormat.Bc3);
    private byte[] top = [], next = [], flipped = [], chain = [], check = [];

    internal PortraitEncoder()
    {
        encoder.OutputOptions.GenerateMipMaps = false;
        encoder.OutputOptions.Quality = CompressionQuality.Balanced;
        encoder.Options.IsParallel = false;
    }

    internal static int ChainLength(int width, int height)
    {
        int length = 0;
        if (width < 1 || height < 1 || (width | height) % 4 != 0 || (long)width * height > int.MaxValue / 4)
            throw new InvalidDataException("Invalid texture dimensions.");
        while (true)
        {
            length = checked(length + 16 * ((width + 3) / 4) * ((height + 3) / 4));
            if (width == 1 && height == 1) return length;
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
        }
    }

    internal EncodedImage Encode(byte[] png, CancellationToken cancel)
    {
        var (width, height, corrected) = ReadPng(png);
        int total = ChainLength(width, height);
        Ensure(ref chain, total);
        Ensure(ref check, total);
        Ensure(ref flipped, checked(width * height * 4));
        Ensure(ref next, checked(Math.Max(1, width / 2) * Math.Max(1, height / 2) * 4));

        int w = width, h = height, offset = 0;
        byte[] source = top, target = next;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            // 图像逻辑行自上而下，Unity 原始纹理从底行开始。块尾复制末列、末行。
            int pw = RoundBlock(w), ph = RoundBlock(h);
            for (int y = 0; y < ph; y++)
            {
                int src = Math.Max(0, h - 1 - y) * w * 4;
                int dst = y * pw * 4;
                Buffer.BlockCopy(source, src, flipped, dst, w * 4);
                for (int x = w; x < pw; x++)
                    Buffer.BlockCopy(source, src + 4 * (w - 1), flipped, dst + x * 4, 4);
            }
            var blocks = encoder.EncodeToRawBytes(flipped.AsSpan(0, pw * ph * 4), pw, ph, PixelFormat.Bgra32)[0];
            if (blocks.Length != pw * ph) throw new InvalidDataException("Unexpected BC3 block count.");
            blocks.CopyTo(chain, offset);
            offset += blocks.Length;
            if (w == 1 && h == 1) break;
            int dw = Math.Max(1, w / 2), dh = Math.Max(1, h / 2);
            Downsample(source, w, h, target, dw, dh);
            (source, target) = (target, source);
            w = dw;
            h = dh;
        }
        if (offset != total) throw new InvalidDataException("Unexpected mip chain length.");
        var payload = Zstd.Compress(chain, total);
        Zstd.Decompress(payload, payload.Length, check, total);
        if (!chain.AsSpan(0, total).SequenceEqual(check.AsSpan(0, total)))
            throw new InvalidDataException("Zstd round-trip mismatch.");
        return new(width, height, payload, corrected);
    }

    private static int RoundBlock(int n) => checked(n + 3) & ~3;

    private static void Ensure(ref byte[] bytes, int count)
    {
        if (bytes.Length < count) bytes = GC.AllocateUninitializedArray<byte>(count);
    }

    private (int Width, int Height, bool Corrected) ReadPng(byte[] bytes)
    {
        if (!PngCompatibility.HasSignature(bytes))
            throw new BadImageException("Missing PNG signature or header.");
        bool corrected = PngCompatibility.Validate(bytes);
        try
        {
            using var stream = new MemoryStream(bytes, false);
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile |
                BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapSource frame = decoder.Frames[0];
            if (frame.Format != PixelFormats.Bgra32)
                frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int w = frame.PixelWidth, h = frame.PixelHeight;
            int width = RoundBlock(w), height = RoundBlock(h);
            if ((long)width * height > Array.MaxLength / 4)
                throw new BadImageException("PNG exceeds the supported pixel buffer size.");
            int stride = width * 4;
            Ensure(ref top, stride * height);
            if (w != width || h != height) Array.Clear(top, 0, stride * height);
            frame.CopyPixels(top, stride, ((height - h) / 2) * stride + (width - w) / 2 * 4);
            return (width, height, corrected);
        }
        catch (Exception ex) when (ex is FileFormatException or FormatException or COMException or
                                   NotSupportedException or ArgumentException or OverflowException)
        {
            throw new BadImageException("Windows could not decode this PNG.", ex);
        }
    }

    // 透明度参与颜色加权，避免透明区的隐藏颜色在缩小后污染人物边缘。奇数边长也覆盖最后一行或列。
    private static void Downsample(byte[] src, int w, int h, byte[] dst, int dw, int dh)
    {
        int dest = 0;
        for (int y = 0; y < dh; y++)
        {
            int y0 = y * h / dh, y1 = (y + 1) * h / dh;
            for (int x = 0; x < dw; x++)
            {
                int x0 = x * w / dw, x1 = (x + 1) * w / dw;
                int b = 0, g = 0, r = 0, a = 0;
                for (int row = y0; row < y1; row++)
                {
                    int pos = (row * w + x0) * 4;
                    for (int col = x0; col < x1; col++, pos += 4)
                    {
                        int alpha = src[pos + 3];
                        b += src[pos] * alpha;
                        g += src[pos + 1] * alpha;
                        r += src[pos + 2] * alpha;
                        a += alpha;
                    }
                }
                int area = (y1 - y0) * (x1 - x0);
                int divisor = Math.Max(1, a);
                dst[dest++] = (byte)((b + a / 2) / divisor);
                dst[dest++] = (byte)((g + a / 2) / divisor);
                dst[dest++] = (byte)((r + a / 2) / divisor);
                dst[dest++] = (byte)((a + area / 2) / area);
            }
        }
    }
}

internal sealed class BadImageException(string reason, Exception? inner = null) : Exception(reason, inner);

internal static class Zstd
{
    private const string Library = "libzstd.dll";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint ZSTD_compressBound(nuint size);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint ZSTD_compress([Out] byte[] dst, nuint capacity, byte[] src, nuint length, int level);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint ZSTD_decompress([Out] byte[] dst, nuint capacity, byte[] src, nuint length);

    internal static byte[] Compress(byte[] source, int length)
    {
        var output = GC.AllocateUninitializedArray<byte>(checked((int)ZSTD_compressBound((nuint)length)));
        nuint size = ZSTD_compress(output, (nuint)output.Length, source, (nuint)length, 3);
        if (size > (nuint)output.Length) throw new InvalidDataException("Zstd compression failed.");
        return output.AsSpan(0, (int)size).ToArray();
    }

    internal static void Decompress(byte[] source, int size, byte[] output, int expected)
    {
        if (ZSTD_decompress(output, (nuint)expected, source, (nuint)size) != (nuint)expected)
            throw new InvalidDataException("Invalid Zstd frame or mip chain length.");
    }
}
