using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FMTextureOptimizer.Converter;

internal record PhotoPair(string Path, BitmapSource Original, BitmapSource Converted, int Bytes, int Position, bool LibraryOnly = false)
{
    internal static PhotoPair FromBin(IBinSource source, int index)
    {
        var image = source.Images[index];
        var frame = source.Frames[image.Frame];
        byte[] compressed = GC.AllocateUninitializedArray<byte>(frame.Length);
        source.ReadFrame(image.Frame, compressed);
        var view = Decode(new(frame.Width, frame.Height, compressed, false), frame.Width, frame.Height);
        return new(image.Path, view, view, compressed.Length, index, true);
    }
    // 预览和转换走同一编码器；只有预览需要借用 WIC 解码还原出的 BC3 顶层。
    internal static PhotoPair? Create(Selection input, CancellationToken token, int position = 0, int step = 1)
    {
        var encoder = new PortraitEncoder();
        for (int i = 0; i < Math.Min(input.Files.Count, 16); i++)
        {
            int index = (position + input.Files.Count + step * i) % input.Files.Count;
            var item = input.Files[index];
            token.ThrowIfCancellationRequested();
            try
            {
                var bytes = File.ReadAllBytes(item.Source(input.Root));
                var result = encoder.Encode(bytes, token, out var original);
                token.ThrowIfCancellationRequested();
                if (!original.IsFrozen) original.Freeze();
                var converted = Decode(result, original.PixelWidth, original.PixelHeight);
                return new(item.Path, original, converted, result.Payload.Length, index);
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
        int w = decoded.PixelWidth, h = decoded.PixelHeight;
        var pixels = new byte[checked(w * h * 4)];
        decoded.CopyPixels(pixels, w * 4, 0);
        return Bitmap(w, h, pixels);
    }

    private static BitmapSource Bitmap(int width, int height, byte[] pixels)
    {
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    private static BitmapSource Decode(EncodedImage image, int w, int h)
    {
        int pw = image.Width, ph = image.Height;
        byte[] chain = [];
        BinFormat.VerifyFrame(new(0, image.Payload.Length, pw, ph, 0), image.Payload, ref chain);
        // DDS 文件头只供内存预览，纹理包存的仍是完整裸块链。
        // https://learn.microsoft.com/windows/win32/direct3ddds/dds-header
        using var dds = new MemoryStream(128 + pw * ph);
        using var writer = new BinaryWriter(dds);
        int[] header =
        [
            0x20534444, 124, 0x81007, ph, pw, pw * ph, 0, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            32, 4, 0x35545844, 0, 0, 0, 0, 0, 0x1000, 0, 0, 0, 0
        ];
        foreach (int field in header) writer.Write(field);
        writer.Write(chain, 0, pw * ph);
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
