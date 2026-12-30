using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FMTextureOptimizer;

// 旧包固定为 BC3，混合图包由每帧的格式决定 Unity 纹理布局。
internal static unsafe class Bc3Texture
{
    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nuint ZSTD_decompress(byte* dst, nuint capacity, byte* src, nuint length);

    internal static Texture2D Read(TextureArchive pack, ImageEntry entry, out Timings costs)
    {
        long start = Stopwatch.GetTimestamp();
        var bytes = pack.ReadBlock(entry);
        var frame = new BinFrame(entry.Offset, entry.Length, entry.Width, entry.Height, 0);
        return Upload(frame, bytes.AsSpan(0, entry.Length), start, out costs);
    }

    internal static Texture2D Read(IBinSource source, int frameIndex, out Timings costs)
    {
        long start = Stopwatch.GetTimestamp();
        var frame = source.Frames[frameIndex];
        var buffer = ArrayPool<byte>.Shared.Rent(frame.Length);
        try
        {
            var bytes = buffer.AsSpan(0, frame.Length);
            source.ReadFrame(frameIndex, bytes);
            return Upload(frame, bytes, start, out costs);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static Texture2D Upload(BinFrame frame, ReadOnlySpan<byte> bytes, long start, out Timings costs)
    {
        long loaded = Stopwatch.GetTimestamp();
        var format = frame.IsBc1 ? TextureFormat.DXT1 : TextureFormat.DXT5;
        var texture = new Texture2D(frame.Width, frame.Height, format, true, false);
        try
        {
            if (texture.format != format) throw new NotSupportedException($"{format} is unavailable.");
            int size = frame.DecodedBytes;
            // Unity 持有目标内存。写入前核实每级布局的总容量，Apply 后不再使用指针。
            var dst = (byte*)texture.GetWritableImageData(0);
            if (dst == null || texture.GetImageDataSize() != (nuint)size)
                throw new InvalidDataException($"Unexpected {format} mip layout.");
            FrameDecoder.Decode(frame, bytes, new Span<byte>(dst, size));
            long expanded = Stopwatch.GetTimestamp();
            texture.Apply(false, false);
            costs = new(loaded - start, expanded - loaded, Stopwatch.GetTimestamp() - expanded);
            return texture;
        }
        catch
        {
            Object.Destroy(texture);
            throw;
        }
    }
}
