using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using PixelFormat = BCnEncoder.Encoder.PixelFormat;

namespace FMTextureOptimizer.Converter;

internal readonly record struct EncodedImage(int Width, int Height, byte[] Payload, bool Corrected,
    PortraitKind Portrait = PortraitKind.Unknown);

// 每个编码槽独占可复用缓冲区。BC3 各级都从未压缩的上一级缩小。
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

    internal EncodedImage Encode(byte[] bytes, CancellationToken cancel, out BitmapSource original, bool classify = false)
    {
        original = ReadSource(bytes, out bool corrected);
        int width = RoundBlock(original.PixelWidth), height = RoundBlock(original.PixelHeight);
        int stride = width * 4;
        Ensure(ref top, stride * height);
        if (original.PixelWidth != width || original.PixelHeight != height) Array.Clear(top, 0, stride * height);
        int start = ((height - original.PixelHeight) / 2) * stride + (width - original.PixelWidth) / 2 * 4;
        try { original.CopyPixels(top, stride, start); }
        catch (Exception ex) when (IsDecodeError(ex))
        {
            throw new BadImageException("Windows could not read the image pixels.", ex);
        }
        int total = checked((int)BinFrame.ChainBytes(width, height));
        Ensure(ref chain, total);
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
        BinFormat.VerifyFrame(new(0, payload.Length, width, height, 0), payload, ref check);
        if (!chain.AsSpan(0, total).SequenceEqual(check.AsSpan(0, total)))
            throw new InvalidDataException("Zstd round-trip mismatch.");
        var portrait = classify ? PortraitClassifier.Classify(chain.AsSpan(0, total), width, height) : PortraitKind.Unknown;
        return new(width, height, payload, corrected, portrait);
    }

    private static int RoundBlock(int n) => checked(n + 3) & ~3;

    private static void Ensure(ref byte[] bytes, int count)
    {
        if (bytes.Length < count) bytes = GC.AllocateUninitializedArray<byte>(count);
    }

    internal static void ValidateSource(byte[] bytes)
    {
        if (PngCompatibility.HasSignature(bytes)) PngCompatibility.Validate(bytes);
        else _ = ReadSource(bytes, out _);
    }

    // WIC 可能把内存分配失败或系统提交量不足包装成 COM 异常，不能按损坏的 JPEG 重试或跳过。
    internal static bool IsMemoryError(Exception ex) =>
        ex is OutOfMemoryException || (uint)ex.HResult is 0x8007000E or 0x80070008 or 0x800705AF ||
        ex.InnerException is { } inner && IsMemoryError(inner);

    private static bool IsDecodeError(Exception ex) => !IsMemoryError(ex) &&
        ex is FormatException or COMException or NotSupportedException or ArgumentException or OverflowException or IOException;

    private static void CheckDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)RoundBlock(width) * RoundBlock(height) > Array.MaxLength / 4)
            throw new BadImageException("Image exceeds the supported pixel buffer size.");
    }

    private static bool IsWebP(byte[] bytes) => bytes.Length >= 12 && bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
        bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8);

    // 批次调度只看文件头。JPEG 逐段跳到帧头，忽略 APP 段内可能存在的缩略图。
    internal static (int Width, int Height) Dimensions(byte[] bytes)
    {
        if (PngCompatibility.HasSignature(bytes))
            return (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)),
                    BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
        if (IsWebP(bytes)) return WebPDimensions(bytes);
        if (bytes is not [0xff, 0xd8, 0xff, ..]) return default;
        for (int pos = 2; pos < bytes.Length && bytes[pos] == 0xff;)
        {
            while (pos < bytes.Length && bytes[pos] == 0xff) pos++;
            if (pos > bytes.Length - 3) break;
            byte marker = bytes[pos++];
            if (marker is 0xda or 0xd9) break;
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos));
            if (length < 2 || length > bytes.Length - pos) break;
            if (length >= 7 && marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
                return (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos + 5)),
                        BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos + 3)));
            pos += length;
        }
        return default;
    }

    // 图包可能给 WebP 或 JPEG 沿用 .png 文件名。以内容选择解码器，原路径仍用于游戏映射。
    private static BitmapSource ReadSource(byte[] bytes, out bool corrected)
    {
        corrected = false;
        try
        {
            if (IsWebP(bytes)) return ReadWebP(bytes);

            bool png = PngCompatibility.HasSignature(bytes);
            if (png) corrected = PngCompatibility.Validate(bytes);
            else if (bytes is not [0xff, 0xd8, 0xff, ..])
                throw new BadImageException("Expected a PNG, JPEG or static WebP image.");
            else if (bytes.AsSpan(2).LastIndexOf<byte>([0xff, 0xd9]) < 0)
                throw new BadImageException("Incomplete JPEG stream.");

            try { return ReadWic(bytes, png); }
            catch (Exception ex) when (!png && IsDecodeError(ex))
            {
                byte[]? clean = WithoutAdobeMetadata(bytes);
                if (clean == null) throw;
                corrected = true;
                return ReadWic(clean, false);
            }
        }
        catch (Exception ex) when (IsDecodeError(ex))
        {
            throw new BadImageException("Windows could not decode this image.", ex);
        }
    }

    private static BitmapSource ReadWic(byte[] bytes, bool png)
    {
        using var stream = new MemoryStream(bytes, false);
        const BitmapCreateOptions options = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.PreservePixelFormat;
        BitmapDecoder decoder = png
            ? new PngBitmapDecoder(stream, options, BitmapCacheOption.OnLoad)
            : new JpegBitmapDecoder(stream, options, BitmapCacheOption.OnLoad);
        BitmapSource frame = decoder.Frames[0];
        CheckDimensions(frame.PixelWidth, frame.PixelHeight);
        return frame.Format == PixelFormats.Bgra32 ? frame :
            new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
    }

    // 部分球场图的 XMP 或 Photoshop 信息会导致 WIC 拒绝整个 JPEG。
    // 只在解码失败时从内存副本略过这些 APP 段，保留原始压缩像素和其他标记。
    private static byte[]? WithoutAdobeMetadata(byte[] bytes)
    {
        int keep = 0;
        using var clean = new MemoryStream();
        for (int i = 2; i <= bytes.Length - 4 && bytes[i] == 0xff && bytes[i + 1] is >= 0xe0 and <= 0xef;)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i + 2));
            if (length < 2 || length > bytes.Length - i - 2) return null;
            var payload = bytes.AsSpan(i + 4, length - 2);
            if ((bytes[i + 1] == 0xe1 && payload.StartsWith("http://ns.adobe.com/"u8)) ||
                (bytes[i + 1] == 0xed && payload.StartsWith("Photoshop 3.0"u8)))
            {
                clean.Write(bytes, keep, i - keep);
                keep = i + 2 + length;
            }
            i += 2 + length;
        }
        if (keep == 0) return null;
        clean.Write(bytes, keep, bytes.Length - keep);
        return clean.ToArray();
    }

    [DllImport("libwebp.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WebPGetInfo(byte[] data, nuint size, out int width, out int height);

    [DllImport("libwebp.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr WebPINewRGB(int mode, IntPtr output, nuint capacity, int stride);

    [DllImport("libwebp.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WebPIAppend(IntPtr decoder, byte[] data, nuint size);

    [DllImport("libwebp.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void WebPIDelete(IntPtr decoder);

    private static (int Width, int Height) WebPDimensions(byte[] bytes)
    {
        try
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) > bytes.Length - 8 ||
                WebPGetInfo(bytes, (nuint)bytes.Length, out int width, out int height) == 0)
                throw new BadImageException("Invalid WebP header.");
            if (bytes.Length > 20 && bytes.AsSpan(12, 4).SequenceEqual("VP8X"u8) && (bytes[20] & 2) != 0)
                throw new BadImageException("Animated WebP is not supported.");
            return (width, height);
        }
        catch (DllNotFoundException ex)
        {
            // 部分 Windows 环境未安装 WebP 所需的 VC 运行库，其余格式仍可继续转换。
            throw new BadImageException("WebP decoder unavailable. Check the Microsoft Visual C++ x64 runtime.", ex);
        }
    }

    private static BitmapSource ReadWebP(byte[] bytes)
    {
        var (width, height) = WebPDimensions(bytes);
        CheckDimensions(width, height);
        byte[] pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
        // 简单解码接口只返回空指针。通过状态码区分原生内存不足与无效像素数据。
        // https://github.com/webmproject/libwebp/blob/v1.6.0/src/webp/decode.h
        const int bgra = 3, outOfMemory = 1;
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        IntPtr decoder = IntPtr.Zero;
        try
        {
            decoder = WebPINewRGB(bgra, pinned.AddrOfPinnedObject(), (nuint)pixels.Length, width * 4);
            if (decoder == IntPtr.Zero) throw new OutOfMemoryException();
            int status = WebPIAppend(decoder, bytes, (nuint)bytes.Length);
            if (status == outOfMemory) throw new OutOfMemoryException();
            if (status != 0) throw new BadImageException("Invalid WebP pixel data.");
        }
        finally
        {
            if (decoder != IntPtr.Zero) WebPIDelete(decoder);
            pinned.Free();
        }
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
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

    internal static byte[] Compress(byte[] source, int length)
    {
        var output = GC.AllocateUninitializedArray<byte>(checked((int)ZSTD_compressBound((nuint)length)));
        nuint size = ZSTD_compress(output, (nuint)output.Length, source, (nuint)length, 3);
        if (size > (nuint)output.Length) throw new InvalidDataException("Zstd compression failed.");
        return output.AsSpan(0, (int)size).ToArray();
    }
}
