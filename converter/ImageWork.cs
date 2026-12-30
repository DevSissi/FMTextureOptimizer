using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FMTextureOptimizer.Converter;

internal sealed class ImageMemoryException(string path, int width, int height, int processed, Exception inner)
    : OutOfMemoryException($"Out of memory encoding {path}" + (width > 0 && height > 0 ? $" ({width}x{height})" : "") +
        $". Images processed: {processed}. Close other applications or use --low-memory. " +
        "If this image still fails on its own, more memory may be needed.", inner)
{
    internal string Path => path;
    internal int Width => width;
    internal int Height => height;
    internal int Processed => processed;
}

// 一个批次先并行读取原件，再按预算分组编码。重复图片借用首项的帧或错误，不保留多份像素。
internal sealed class ImageWork
{
    private readonly string path;
    private readonly int width, height;
    private readonly CompressionMode compression;
    internal byte[]? Bytes;
    internal byte[] Hash { get; } = [];
    internal string? Error { get; private set; }
    internal ImageWork? Duplicate;
    internal EncodedImage Encoded;

    internal ImageWork(Input item, string root, int processed, CompressionMode compression = CompressionMode.Performance)
    {
        path = item.Source(root);
        this.compression = compression;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.LongLength != item.Size ||
                TextureMappings.Stamp.Read(path) != new TextureMappings.Stamp(item.Size, item.ModifiedUtc))
            {
                Error = "Original changed after scanning.";
                return;
            }
            // 老 PNG 的兼容修正会改动内存副本。核验原件必须使用修正前的摘要。
            Hash = SHA256.HashData(bytes);
            (width, height) = PortraitEncoder.Dimensions(bytes);
            Bytes = bytes;
        }
        catch (BadImageException ex) { Error = ex.Message; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            Error = ex.GetType().Name;
        }
        catch (OutOfMemoryException ex) { throw new ImageMemoryException(path, width, height, processed, ex); }
    }

    private long Pixels => Math.Min(Array.MaxLength, ((width + 3L) & ~3L) * ((height + 3L) & ~3L));

    internal long EstimatedBytes
    {
        get
        {
            if (Bytes == null) return 0;
            // 无法识别尺寸时只尝试单张，仍由实际解码器判断是否合法。
            if (width <= 0 || height <= 0) return 1L << 30;
            // 常规预算涵盖 WIC、像素、mip 链和回读。Crunch 编码 352² 透明图实测额外提交约 74 MiB，
            // 原生码表有固定开销，聚类工作区则随图片像素数增长。
            long budget = 40 * Pixels;
            return PortraitEncoder.UsesCrunch(compression, width, height)
                ? budget + (80L << 20) + 48 * Pixels : budget;
        }
    }

    internal void Encode(ref PortraitEncoder? worker, long share, CancellationToken token, int processed)
    {
        if (Bytes == null) return;
        token.ThrowIfCancellationRequested();
        try
        {
            // 只让常见小图复用固定槽位。大图编码器随当前调用释放，线程池换线程不会累积大缓冲。
            var encoder = Pixels <= 512 * 512 && EstimatedBytes <= share
                ? worker ??= new PortraitEncoder()
                : new PortraitEncoder();
            Encoded = encoder.Encode(Bytes, token, out _, classify: true, mode: compression);
        }
        catch (BadImageException ex) { Error = ex.Message; }
        catch (Exception ex) when (PortraitEncoder.IsMemoryError(ex))
        {
            throw new ImageMemoryException(path, width, height, processed, ex);
        }
        Bytes = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        internal uint Size, Load;
        internal long Physical, AvailablePhysical, PageFile, AvailablePageFile, Virtual, AvailableVirtual, Extended;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    // 托管堆上限不包含 WIC 等原生内存。额外限制可用物理内存和提交量的占比，避免短时并发占满系统余量。
    internal static long Budget()
    {
        long heap = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes - GC.GetTotalMemory(false);
        long budget = Math.Clamp(heap / 2, 0, 1L << 30);
        var status = new MemoryStatus { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref status))
            budget = Math.Min(budget, Math.Min(status.AvailablePhysical, status.AvailablePageFile) / 4);
        return budget;
    }
}
