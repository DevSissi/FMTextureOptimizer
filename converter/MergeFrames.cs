namespace FMTextureOptimizer.Converter;

// 计划与写入期间由调用方保持输入包打开。相同帧只记录来源和序号，不缓存整包数据。
internal readonly record struct MergeFrame(IBinSource Source, int Index)
{
    internal BinFrame Info => Source.Frames[Index];

    internal ReadOnlySpan<byte> Read(ref byte[] buffer)
    {
        int size = Info.Length;
        if (size > buffer.Length) buffer = GC.AllocateUninitializedArray<byte>(size);
        var data = buffer.AsSpan(0, size);
        Source.ReadFrame(Index, data);
        return data;
    }
}

internal sealed class MergeFrames(int capacity)
{
    private readonly List<MergeFrame> sources = new(capacity);
    private byte[] current = [], other = [];
    internal int Count => sources.Count;
    internal long Bytes { get; private set; }

    internal void Add(IBinSource input)
    {
        for (int i = 0; i < input.Frames.Count; i++)
        {
            Bytes = checked(Bytes + input.Frames[i].Length);
            sources.Add(new(input, i));
        }
    }

    private readonly record struct FrameShape(int Width, int Height, int Length, FrameCodec Codec);

    private static FrameShape Shape(BinFrame frame) => new(frame.Width, frame.Height, frame.Length, frame.Codec);

    internal bool Identical(int a, int b)
    {
        if (a == b) return true;
        var left = sources[a].Info;
        var right = sources[b].Info;
        return Shape(left) == Shape(right) &&
               (left.Checksum == 0 || right.Checksum == 0 || left.Checksum == right.Checksum) &&
               sources[a].Read(ref current).SequenceEqual(sources[b].Read(ref other));
    }

    // 旧包没有帧校验值。只为编码、尺寸与压缩长度相同的候选读取数据，避免预览时顺序读完整包。
    internal List<MergeFrame> Compact(List<BinImage> images, CancellationToken token)
    {
        var used = new bool[sources.Count];
        foreach (var image in images) used[image.Frame] = true;
        var sizes = new HashSet<FrameShape>();
        var duplicates = new HashSet<FrameShape>();
        for (int i = 0; i < sources.Count; i++)
        {
            if (!used[i]) continue;
            var shape = Shape(sources[i].Info);
            if (!sizes.Add(shape)) duplicates.Add(shape);
        }

        // 候选链只指向已整理完的前缀，可以复用帧表，不再复制全部来源。
        int count = 0;
        var remap = new int[sources.Count];
        var candidates = new Dictionary<(FrameShape, uint), int>();
        var next = new int[sources.Count];
        for (int i = 0; i < sources.Count; i++)
        {
            if (!used[i]) continue;
            token.ThrowIfCancellationRequested();
            var source = sources[i];
            var shape = Shape(source.Info);
            if (duplicates.Contains(shape))
            {
                uint checksum = source.Info.Checksum;
                ReadOnlySpan<byte> data = default;
                if (checksum == 0)
                {
                    data = source.Read(ref current);
                    checksum = BinFormat.Checksum(data);
                }
                var key = (shape, checksum);
                // CRC 只筛候选。即便发生碰撞，也要保留每一份不同的数据供后续比较。
                int head = candidates.GetValueOrDefault(key, -1);
                int match = head;
                while (match >= 0)
                {
                    if (data.IsEmpty) data = source.Read(ref current);
                    if (data.SequenceEqual(sources[match].Read(ref other))) break;
                    match = next[match];
                }
                if (match >= 0)
                {
                    remap[i] = match;
                    continue;
                }
                next[count] = head;
                candidates[key] = count;
            }
            remap[i] = count;
            sources[count++] = source;
        }
        sources.RemoveRange(count, sources.Count - count);
        for (int i = 0; i < images.Count; i++)
            images[i] = images[i] with { Frame = remap[images[i].Frame] };
        return sources;
    }
}
