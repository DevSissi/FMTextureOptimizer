using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FMTextureOptimizer.Converter;

internal static class CodecLabels
{
    internal static string DisplayName(this FrameCodec codec) => codec switch
    {
        FrameCodec.Bc1Zstd => "BC1 + Zstd",
        FrameCodec.Bc3Zstd => "BC3 + Zstd",
        FrameCodec.Bc1Crunch => "BC1 + Crunch",
        FrameCodec.Bc3Crunch => "BC3 + Crunch",
        _ => throw new InvalidDataException("Unknown texture frame codec.")
    };
}

internal record PhotoPair(string Path, BitmapSource Original, BitmapSource Converted, BinFrame Frame, int Position,
    bool LibraryOnly = false)
{
    internal string CodecName => Frame.Codec.DisplayName();

    internal static PhotoPair FromBin(IBinSource source, int index)
    {
        var image = source.Images[index];
        var frame = source.Frames[image.Frame];
        byte[] compressed = GC.AllocateUninitializedArray<byte>(frame.Length);
        source.ReadFrame(image.Frame, compressed);
        var view = Decode(frame, compressed, frame.Width, frame.Height);
        return new(image.Path, view, view, frame, index, true);
    }

    // 预览和转换走同一编码器，只有预览需要借用 WIC 解码还原出的纹理顶层。
    internal static PhotoPair? Create(Selection input, CancellationToken token, int? position, CompressionMode mode)
    {
        var encoder = new PortraitEncoder();
        // 首次预览允许从前几张里挑可用样图。翻页时只读指定图片，避免把缺图误显示成相邻页。
        for (int i = 0; i < Math.Min(input.Files.Count, position.HasValue ? 1 : 16); i++)
        {
            int index = position ?? i;
            var item = input.Files[index];
            token.ThrowIfCancellationRequested();
            try
            {
                var bytes = File.ReadAllBytes(item.Source(input.Root));
                var result = encoder.Encode(bytes, token, out var original, mode: mode);
                token.ThrowIfCancellationRequested();
                if (!original.IsFrozen) original.Freeze();
                var converted = Decode(result.Frame, result.Payload, original.PixelWidth, original.PixelHeight);
                return new(item.Path, original, converted, result.Frame, index);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                BadImageException or FormatException or NotSupportedException or COMException)
            {
                // 只检查少量候选；具体文件错误由转换阶段逐项汇报。
            }
        }
        return null;
    }

    private static BitmapSource Read(Stream stream)
    {
        BitmapSource decoded = BitmapDecoder.Create(stream,
            BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.OnLoad).Frames[0];
        if (decoded.Format != PixelFormats.Bgra32)
            decoded = new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
        return decoded;
    }

    private static BitmapSource Bitmap(int width, int height, byte[] pixels)
    {
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private static BitmapSource Decode(BinFrame frame, byte[] payload, int w, int h)
    {
        int pw = frame.Width, ph = frame.Height;
        byte[] chain = [];
        BinFormat.VerifyFrame(frame, payload, ref chain);
        // DDS 预览只写顶层。块对齐后，DXT1 每 16 个像素占 8 字节，DXT5 占 16 字节。
        // https://learn.microsoft.com/windows/win32/direct3ddds/dds-header
        int topBytes = pw * ph / (frame.IsBc1 ? 2 : 1);
        int fourCC = frame.IsBc1 ? 0x31545844 : 0x35545844;
        using var dds = new MemoryStream(128 + topBytes);
        using var writer = new BinaryWriter(dds);
        int[] header =
        [
            0x20534444, 124, 0x81007, ph, pw, topBytes, 0, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            32, 4, fourCC, 0, 0, 0, 0, 0, 0x1000, 0, 0, 0, 0
        ];
        foreach (int field in header) writer.Write(field);
        writer.Write(chain, 0, topBytes);
        writer.Flush();
        dds.Position = 0;
        var raw = new byte[pw * ph * 4];
        Read(dds).CopyPixels(raw, pw * 4, 0);
        int left = (pw - w) / 2, top = (ph - h) / 2;
        var cropped = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            Buffer.BlockCopy(raw, ((ph - 1 - top - y) * pw + left) * 4, cropped, y * w * 4, w * 4);
        return Bitmap(w, h, cropped);
    }
}
