using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BCnEncoder.Encoder;
using BCnEncoder.Shared;
using PixelFormat = BCnEncoder.Encoder.PixelFormat;

namespace FMTextureOptimizer.Converter;

internal enum CompressionMode { Performance, Space }

internal readonly record struct EncodedImage(int Width, int Height, byte[] Payload, bool Corrected,
    PortraitKind Portrait = PortraitKind.Unknown, FrameCodec Codec = FrameCodec.Bc3Zstd)
{
    internal BinFrame Frame => new(0, Payload.Length, Width, Height, 0, Codec);
}

// 每个编码槽独占可复用缓冲区。两种模式都从未压缩的上一级缩小。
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

    internal static bool UsesCrunch(CompressionMode mode, int width, int height) =>
        mode == CompressionMode.Space && Math.Max(width, height) <= FrameDecoder.CrunchMaxDimension;

    internal EncodedImage Encode(byte[] bytes, CancellationToken cancel, out BitmapSource original, bool classify = false,
        CompressionMode mode = CompressionMode.Performance, bool forceBc3 = false)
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
        // 原件核验须重现旧版 BC3。新图按实际画布选格式，补齐的透明边也要保留。
        bool bc1 = !forceBc3 && IsOpaque(top.AsSpan(0, stride * height));
        bool crunch = !forceBc3 && UsesCrunch(mode, width, height);
        var codec = (crunch, bc1) switch
        {
            (false, false) => FrameCodec.Bc3Zstd,
            (false, true) => FrameCodec.Bc1Zstd,
            (true, false) => FrameCodec.Bc3Crunch,
            (true, true) => FrameCodec.Bc1Crunch
        };
        int bc3Bytes = checked((int)BinFrame.ChainBytes(width, height));
        // BC3 每个填充后的像素恰占 1 字节，四倍是紧凑 RGBA 链的上界。
        Ensure(ref chain, crunch ? checked(4 * bc3Bytes) : bc1 ? bc3Bytes / 2 : bc3Bytes);
        if (!crunch) Ensure(ref flipped, stride * height);
        Ensure(ref next, checked(Math.Max(1, width / 2) * Math.Max(1, height / 2) * 4));

        int w = width, h = height, offset = 0;
        byte[] source = top, target = next;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            offset += crunch ? WriteRgba(source, w, h, chain.AsSpan(offset))
                             : WriteBlocks(source, w, h, chain.AsSpan(offset), bc1);
            if (w == 1 && h == 1) break;
            int dw = Math.Max(1, w / 2), dh = Math.Max(1, h / 2);
            Downsample(source, w, h, target, dw, dh);
            (source, target) = (target, source);
            w = dw;
            h = dh;
        }
        cancel.ThrowIfCancellationRequested();
        byte[] payload;
        if (crunch) payload = CrunchEncoder.Compress(chain, offset, width, height, bc1);
        else if (bc1)
        {
            // 缩略层已全部编码，可以复用翻转缓冲区存放分量。
            int length = Bc1Planes.ByteCount(offset);
            Bc1Planes.Split(chain.AsSpan(0, offset), flipped.AsSpan(0, length));
            payload = Zstd.Compress(flipped, length, 10);
        }
        else payload = Zstd.Compress(chain, offset, 3);

        cancel.ThrowIfCancellationRequested();
        var image = new EncodedImage(width, height, payload, corrected, Codec: codec);
        BinFormat.VerifyFrame(image.Frame, payload, ref check);
        if (!crunch && !chain.AsSpan(0, offset).SequenceEqual(check.AsSpan(0, image.Frame.DecodedBytes)))
            throw new InvalidDataException("Zstd round-trip mismatch.");
        if (!classify) return image;
        var portrait = bc1 ? PortraitKind.FullCard : PortraitClassifier.Classify(check, width, height);
        return image with { Portrait = portrait };
    }

    private static bool IsOpaque(ReadOnlySpan<byte> pixels)
    {
        for (int i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 255) return false;
        return true;
    }

    // Crunch 接受底行在前的紧凑 RGBA，各层的块边界由原生编码器处理。
    private static int WriteRgba(byte[] source, int w, int h, Span<byte> destination)
    {
        int pos = 0;
        for (int y = h - 1; y >= 0; y--)
        {
            int src = y * w * 4;
            for (int x = 0; x < w; x++, src += 4)
            {
                destination[pos++] = source[src + 2];
                destination[pos++] = source[src + 1];
                destination[pos++] = source[src];
                destination[pos++] = source[src + 3];
            }
        }
        return pos;
    }

    private int WriteBlocks(byte[] source, int w, int h, Span<byte> destination, bool bc1)
    {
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
        if (!bc1)
        {
            blocks.AsSpan().CopyTo(destination);
            return blocks.Length;
        }

        // 复用 BC3 颜色块，保持现版画质。交换端点时同时交换索引 0、1 及 2、3，
        // 使 BC1 保持四色模式。等色端点只选索引 0，避免索引 3 被解释为透明。
        // https://learn.microsoft.com/windows/win32/direct3d10/d3d10-graphics-programming-guide-resources-block-compression
        var srcWords = MemoryMarshal.Cast<byte, uint>(blocks.AsSpan());
        var dstWords = MemoryMarshal.Cast<byte, uint>(destination);
        for (int i = 0; i < srcWords.Length; i += 4)
        {
            uint pair = srcWords[i + 2], indices = srcWords[i + 3];
            uint a = pair & 0xffff, b = pair >> 16;
            if (a < b)
            {
                pair = (a << 16) | b;
                indices ^= 0x55555555;
            }
            else if (a == b) indices = 0;
            dstWords[i / 2] = pair;
            dstWords[i / 2 + 1] = indices;
        }
        return blocks.Length / 2;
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
    internal static (int Width, int Height) Dimensions(byte[] bytes, long? fileLength = null)
    {
        if (PngCompatibility.HasSignature(bytes))
            return (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)),
                    BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
        if (IsWebP(bytes)) return WebPDimensions(bytes, fileLength);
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
    internal static BitmapSource ReadSource(byte[] bytes, out bool corrected)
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

    private static (int Width, int Height) WebPDimensions(byte[] bytes, long? fileLength = null)
    {
        try
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) > (fileLength ?? bytes.Length) - 8 ||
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

    internal static byte[] Compress(byte[] source, int length, int level)
    {
        var output = GC.AllocateUninitializedArray<byte>(checked((int)ZSTD_compressBound((nuint)length)));
        nuint size = ZSTD_compress(output, (nuint)output.Length, source, (nuint)length, level);
        if (size > (nuint)output.Length) throw new InvalidDataException("Zstd compression failed.");
        return output.AsSpan(0, (int)size).ToArray();
    }
}
