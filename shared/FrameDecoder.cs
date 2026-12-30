using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;

namespace FMTextureOptimizer;

internal static class FrameDecoder
{
    internal const string CrunchLibrary = "fmtocrunch.dll";
    internal const int CrunchMaxDimension = 4096;

    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint ZSTD_findFrameCompressedSize(ref byte source, nuint length);

    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nuint ZSTD_decompress(ref byte output, nuint capacity, ref byte source, nuint length);

    [DllImport(CrunchLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern int fmto_crunch_decode(ref byte data, int size, int width, int height, int alpha,
        ref byte output, int outputBytes);

    /// <summary>从独立帧还原完整 BC1 或 BC3 块链。目标可以直接指向 Unity 纹理内存。</summary>
    internal static void Decode(BinFrame frame, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (source.Length != frame.Length || destination.Length != frame.DecodedBytes)
            throw new InvalidDataException("Unexpected texture buffer length.");
        switch (frame.Codec)
        {
            case FrameCodec.Bc3Zstd:
                Decompress(source, destination);
                break;
            case FrameCodec.Bc1Zstd:
                int length = Bc1Planes.ByteCount(destination.Length);
                var buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    var planes = buffer.AsSpan(0, length);
                    Decompress(source, planes);
                    Bc1Planes.Restore(planes, destination);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                break;
            case FrameCodec.Bc1Crunch:
            case FrameCodec.Bc3Crunch:
                if (fmto_crunch_decode(ref MemoryMarshal.GetReference(source), source.Length, frame.Width, frame.Height,
                        frame.IsBc1 ? 0 : 1, ref MemoryMarshal.GetReference(destination), destination.Length) != 1)
                    throw new InvalidDataException("Invalid Crunch frame or mip chain.");
                break;
            default:
                throw new InvalidDataException("Unsupported texture codec.");
        }
    }

    private static void Decompress(ReadOnlySpan<byte> source, Span<byte> output)
    {
        // ZSTD_decompress 接受串联帧，单看解压长度无法发现附加的空帧。
        nuint size = (nuint)source.Length;
        if (ZSTD_findFrameCompressedSize(ref MemoryMarshal.GetReference(source), size) != size ||
            ZSTD_decompress(ref MemoryMarshal.GetReference(output), (nuint)output.Length,
                ref MemoryMarshal.GetReference(source), size) != (nuint)output.Length)
            throw new InvalidDataException("Expected one Zstd frame with a complete texture chain.");
    }
}

// 每块的两个 RGB565 端点拆成六个分量，跨整个 mip 链分别连续存放，末尾保留原始颜色索引。
// 红蓝分量以降为 5 位的绿色为基准，第二端点再与第一端点作差。差值按字节取模。
internal static class Bc1Planes
{
    internal static int ByteCount(int bc1Bytes) => checked(bc1Bytes / 8 * 10);

    internal static void Split(ReadOnlySpan<byte> blocks, Span<byte> planes)
    {
        int n = blocks.Length / 8;
        var words = MemoryMarshal.Cast<byte, uint>(blocks);
        var indices = MemoryMarshal.Cast<byte, uint>(planes[(6 * n)..]);
        for (int i = 0; i < n; i++)
        {
            uint pair = words[2 * i];
            int a = (ushort)pair, b = (int)(pair >> 16);
            int ga = (a >> 5) & 63, gb = (b >> 5) & 63;
            int ra = (a >> 11) - (ga >> 1), ba = (a & 31) - (ga >> 1);
            planes[i] = (byte)ga;
            planes[n + i] = (byte)(ga - gb);
            planes[2 * n + i] = (byte)ra;
            planes[3 * n + i] = (byte)ba;
            planes[4 * n + i] = (byte)((b >> 11) - (gb >> 1) - ra);
            planes[5 * n + i] = (byte)((b & 31) - (gb >> 1) - ba);
            indices[i] = words[2 * i + 1];
        }
    }

    internal static void Restore(ReadOnlySpan<byte> planes, Span<byte> blocks)
    {
        int n = blocks.Length / 8;
        var words = MemoryMarshal.Cast<byte, uint>(blocks);
        var indices = MemoryMarshal.Cast<byte, uint>(planes[(6 * n)..]);
        for (int i = 0; i < n; i++)
        {
            int ga = planes[i], gb = (byte)(ga - planes[n + i]);
            int ra = planes[2 * n + i], ba = planes[3 * n + i];
            int a = (((ra + (ga >> 1)) & 31) << 11) | (ga << 5) | ((ba + (ga >> 1)) & 31);
            int b = (((ra + planes[4 * n + i] + (gb >> 1)) & 31) << 11) | (gb << 5)
                    | ((ba + planes[5 * n + i] + (gb >> 1)) & 31);
            words[2 * i] = (uint)(a | (b << 16));
            words[2 * i + 1] = indices[i];
        }
    }
}
