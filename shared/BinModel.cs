#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace FMTextureOptimizer;

// 路径相对于图包根目录，统一用 "/"。路径可重名，映射只通过序号引用图像和配置。
internal enum PortraitKind : byte { Unknown, FullCard, Cutout }

// 数值写入 v3 帧表。Bc1Zstd 的端点按分量重排，解压后还要还原为 BC1 块。
internal enum FrameCodec : byte { Bc3Zstd = 0, Bc1Zstd = 1, Bc1Crunch = 2, Bc3Crunch = 3 }

internal readonly record struct BinFrame(long Offset, int Length, int Width, int Height, uint Checksum,
                                         FrameCodec Codec = FrameCodec.Bc3Zstd)
{
    internal int MipCount => 1 + BitOperations.Log2((uint)Math.Max(Width, Height));
    internal bool IsBc1 => Codec is FrameCodec.Bc1Zstd or FrameCodec.Bc1Crunch;
    internal bool IsCrunch => Codec is FrameCodec.Bc1Crunch or FrameCodec.Bc3Crunch;
    internal int DecodedBytes => checked((int)(ChainBytes(Width, Height) / (IsBc1 ? 2 : 1)));

    internal static long ChainBytes(int width, int height, bool mipmaps = true)
    {
        long total = 0;
        while (true)
        {
            total = checked(total + 16L * ((width + 3L) / 4) * ((height + 3L) / 4));
            if (!mipmaps || (width == 1 && height == 1)) return total;
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
        }
    }
}

// 长度和时间都为零表示历史归档已无原件。旧格式没有原件摘要，不能借此推定原图一致。
internal readonly record struct BinImage(string Path, int Frame, long SourceSize, long ModifiedUtc,
                                         PortraitKind Portrait = PortraitKind.Unknown, byte[] SourceHash = null);
internal readonly record struct BinConfig(string Path, long SourceSize, long ModifiedUtc, bool Complete);

// 游戏键可能共用，例如同一赛事的 logo 和 trophy。永久合并依据资源语义，保留原始目标用于兼容。
internal readonly record struct ResourceId(string Kind, string Id, string Variant, string GameKey);
internal readonly record struct BinMapping(int Image, int Config, string Target, ResourceId Resource);

internal interface IBinSource : IDisposable
{
    string FilePath { get; }
    IReadOnlyList<BinFrame> Frames { get; }
    IReadOnlyList<BinImage> Images { get; }
    IReadOnlyList<BinConfig> Configs { get; }
    IReadOnlyList<BinMapping> Mappings { get; }
    void ReadFrame(int index, Span<byte> destination);
}

internal static class BinOrder
{
    internal static int Compare(string left, string right)
    {
        int order = StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(left), Path.GetFileName(right));
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(Path.GetFileName(left), Path.GetFileName(right));
        return order != 0 ? order : StringComparer.Ordinal.Compare(left, right);
    }
}
