using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FMTextureOptimizer;

// 分享版与实验版走同一条完整 mip 链加载路径，解压后仍保留 DXT5 块。
internal static unsafe class Bc3Texture
{
    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl)]
    internal static extern nuint ZSTD_decompress(byte* dst, nuint capacity, byte* src, nuint length);

    internal static Texture2D Read(TextureArchive pack, ImageEntry entry, out Timings costs)
    {
        long start = Stopwatch.GetTimestamp();
        var bytes = pack.ReadBlock(entry);
        return Upload(entry.Width, entry.Height, bytes.AsSpan(0, entry.Length), start, out costs);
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
            return Upload(frame.Width, frame.Height, bytes, start, out costs);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static Texture2D Upload(int width, int height, ReadOnlySpan<byte> bytes, long start, out Timings costs)
    {
        long loaded = Stopwatch.GetTimestamp();
        var texture = new Texture2D(width, height, TextureFormat.DXT5, true, false);
        try
        {
            if (texture.format != TextureFormat.DXT5) throw new NotSupportedException("DXT5 is unavailable.");
            nuint size = checked((nuint)BinFrame.ChainBytes(width, height));
            // Unity 持有目标内存。写入前核实每级布局的总容量，Apply 后不再使用指针。
            var dst = (byte*)texture.GetWritableImageData(0);
            if (dst == null || texture.GetImageDataSize() != size)
                throw new InvalidDataException("Unexpected DXT5 mip layout.");
            fixed (byte* src = bytes)
            {
                if (ZSTD_decompress(dst, size, src, (nuint)bytes.Length) != size)
                    throw new InvalidDataException("Invalid Zstd frame.");
            }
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
