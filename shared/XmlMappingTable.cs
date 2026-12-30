#nullable disable
namespace FMTextureOptimizer;

/// <summary>暂存 XML 原始目标。只保留行号和 UTF-8 内容，写入 BIN 时逐条解析资源键。</summary>
internal sealed class XmlMappingTable : IReadOnlyCollection<BinMapping>
{
    // 两种常规块均为 64 KiB，扩展时不搬迁已经读完的记录。超长目标单独占一块。
    private const int RowsPerBlock = 4096;
    private const int BytesPerBlock = 65536;
    private readonly record struct Row(int Image, int Block, int Offset, int Length);
    private readonly List<Row[]> rows = new();
    private readonly List<byte[]> targets = new();
    private readonly List<(int End, int[] Order)> groups = new();
    private readonly int firstConfig;
    private int used;
    private int Start => groups.Count == 0 ? 0 : groups[^1].End;
    public int Count { get; private set; }

    internal XmlMappingTable(int firstConfig) => this.firstConfig = firstConfig;

    private Row At(int index) => rows[index / RowsPerBlock][index % RowsPerBlock];
    private string Target(Row row) => BinFormat.Utf8.GetString(targets[row.Block], row.Offset, row.Length);

    internal void Add(int image, string target)
    {
        int length = BinFormat.Utf8.GetByteCount(target);
        if (targets.Count == 0 || length > targets[^1].Length - used)
        {
            targets.Add(new byte[Math.Max(BytesPerBlock, length)]);
            used = 0;
        }
        if (Count % RowsPerBlock == 0) rows.Add(new Row[RowsPerBlock]);
        rows[^1][Count % RowsPerBlock] = new Row(image, targets.Count - 1, used, length);
        used += BinFormat.Utf8.GetBytes(target, targets[^1].AsSpan(used));
        Count = checked(Count + 1);
    }

    /// <summary>丢弃损坏配置的全部记录，保留之前配置的目标和顺序。</summary>
    internal void DiscardConfig()
    {
        Count = Start;
        int blocks = Count == 0 ? 0 : (Count - 1) / RowsPerBlock + 1;
        rows.RemoveRange(blocks, rows.Count - blocks);
        var last = Count == 0 ? default : At(Count - 1);
        int keep = Count == 0 ? 0 : last.Block + 1;
        targets.RemoveRange(keep, targets.Count - keep);
        used = last.Offset + last.Length;
    }

    internal void FinishConfig(IReadOnlyList<BinImage> images, CancellationToken token)
    {
        // 按图像路径已有序时直接沿用输入。乱序配置只排序行号，同路径由 XML 原始行序决定先后。
        int[] order = null;
        int start = Start;
        int Compare(int a, int b) => StringComparer.OrdinalIgnoreCase.Compare(
            images[At(a).Image].Path, images[At(b).Image].Path);
        for (int i = start + 1; i < Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (Compare(i - 1, i) <= 0) continue;
            order = Enumerable.Range(start, Count - start).ToArray();
            Array.Sort(order, (a, b) =>
            {
                int delta = Compare(a, b);
                return delta != 0 ? delta : a.CompareTo(b);
            });
            break;
        }
        groups.Add((Count, order));
    }

    internal void ApplyPortraits(List<BinImage> images, CancellationToken token)
    {
        var portraits = new bool[images.Count];
        for (int i = 0; i < Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = At(i);
            if (!portraits[row.Image])
                portraits[row.Image] = ResourceKeys.IsPortrait(ResourceKeys.Parse(Target(row)));
        }
        for (int i = 0; i < images.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var image = images[i];
            var kind = portraits[i] ? PortraitClassifier.ForPath(image.Portrait, image.Path) : PortraitKind.Unknown;
            if (kind != image.Portrait) images[i] = image with { Portrait = kind };
        }
    }

    public IEnumerator<BinMapping> GetEnumerator()
    {
        int start = 0, config = firstConfig;
        foreach (var (end, order) in groups)
        {
            for (int i = start; i < end; i++)
            {
                var row = At(order == null ? i : order[i - start]);
                string target = Target(row);
                yield return new BinMapping(row.Image, config, target, ResourceKeys.Parse(target));
            }
            start = end;
            config++;
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
