using System;
using System.Buffers.Binary;

namespace FMTextureOptimizer;

// 只采样 BC3 首级的透明度，转换、旧包迁移和游戏中未标注的头像沿用相同的判断。
internal static class PortraitClassifier
{
    internal static PortraitKind Classify(ReadOnlySpan<byte> bc3, int width, int height, string relativePath) =>
        ForPath(Classify(bc3, width, height), relativePath);

    // 不同路径可以共用同一个压缩帧。FM Scoreboards 的 ASF 卡片提示仅属于当前路径。
    internal static PortraitKind ForPath(PortraitKind pixels, string relativePath) =>
        relativePath.Contains("ASF", StringComparison.OrdinalIgnoreCase) ? PortraitKind.FullCard : pixels;

    /// <summary>按 Unity 自底向上的块顺序识别头像。宽高含透明补边，无法确认时返回 Unknown。</summary>
    internal static PortraitKind Classify(ReadOnlySpan<byte> bc3, int width, int height)
    {
        // 一般卡片看顶角，圆角卡片再看内缩后的两侧。
        if (width < 5 || height < 5) return PortraitKind.Unknown;
        if (Alpha(bc3, width, 2, height - 3) >= 235 && Alpha(bc3, width, width - 3, height - 3) >= 235)
            return PortraitKind.FullCard;

        int left = width * 8 / 100, right = width - 1 - left;
        int top = height - 1 - height * 8 / 100;
        if (Alpha(bc3, width, left, top) >= 235 && Alpha(bc3, width, right, top) >= 235)
            return PortraitKind.FullCard;

        // 与 MatchPlayerFaceCache.IsStandaloneCutout 一致，边缘透明且中心有主体才可单独用作抠图。
        if (width < 128 || height < 128 || Alpha(bc3, width, width / 2, height / 2) < 64)
            return PortraitKind.Unknown;
        int clearLeft = 0, clearRight = 0;
        for (int i = 1; i <= 5; i++)
        {
            int y = height - 1 - height * i / 10;
            if (Alpha(bc3, width, left, y) <= 51) clearLeft++;
            if (Alpha(bc3, width, right, y) <= 51) clearRight++;
        }
        return clearLeft >= 3 && clearRight >= 3 ? PortraitKind.Cutout : PortraitKind.Unknown;
    }

    private static int Alpha(ReadOnlySpan<byte> bc3, int width, int x, int y)
    {
        // 一个 4×4 块占 16 字节。前 8 字节是两个端点和 16 个三位索引。
        int offset = (y / 4 * ((width + 3) / 4) + x / 4) * 16;
        ulong block = BinaryPrimitives.ReadUInt64LittleEndian(bc3[offset..]);
        int a = (byte)block, b = (byte)(block >> 8);
        int index = (int)(block >> (16 + 3 * ((y & 3) * 4 + (x & 3)))) & 7;
        if (index == 0) return a;
        if (index == 1) return b;
        if (a > b) return ((8 - index) * a + (index - 1) * b) / 7;
        if (index >= 6) return (index - 6) * 255;
        return ((6 - index) * a + (index - 1) * b) / 5;
    }
}
