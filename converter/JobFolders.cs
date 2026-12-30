using System.IO;

namespace FMTextureOptimizer.Converter;

// "." 只选根目录散图，"a/b/." 只选该层，普通路径则选整棵子树。
internal sealed class JobFolders
{
    private readonly Dictionary<string, int> trees = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> direct = new(StringComparer.OrdinalIgnoreCase);

    internal JobFolders(IReadOnlyList<string> folders)
    {
        for (int i = 0; i < folders.Count; i++)
        {
            string directory = DirectoryOf(folders[i]);
            if (directory == "." || directory != folders[i]) direct[directory] = i;
            else trees[directory] = i;
        }
    }

    internal static string DirectoryOf(string key) => key.EndsWith("/.", StringComparison.Ordinal) ? key[..^2] : key;

    internal static string[] Normalize(IEnumerable<string> paths)
    {
        var names = paths.Select(p => p.Replace('\\', '/').TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (string name in names)
            if (name != ".") BinFormat.ValidatePath(DirectoryOf(name));
        var all = new JobFolders(names);
        return names.Where(path => all.FindTree(DirectoryOf(path),
            parentsOnly: !path.EndsWith("/.", StringComparison.Ordinal)) < 0).ToArray();
    }

    internal int Find(string directory) =>
        direct.TryGetValue(directory, out int index) ? index : FindTree(directory, false);

    private int FindTree(string directory, bool parentsOnly)
    {
        if (!parentsOnly && trees.TryGetValue(directory, out int index)) return index;
        int slash;
        while ((slash = directory.LastIndexOf('/')) >= 0)
        {
            directory = directory[..slash];
            if (trees.TryGetValue(directory, out index)) return index;
        }
        return -1;
    }
}

// 只重排索引，保留源文件的压缩帧。源文件和本视图由同一批次管理。
internal sealed class JobSlice : IBinSource
{
    private readonly IBinSource source;
    private readonly List<int> originalFrames = [];
    public string FilePath => source.FilePath;
    public IReadOnlyList<BinFrame> Frames { get; }
    public IReadOnlyList<BinImage> Images { get; }
    public IReadOnlyList<BinConfig> Configs { get; }
    public IReadOnlyList<BinMapping> Mappings { get; }

    internal JobSlice(IBinSource source, string[] include, string[] exclude, CancellationToken token)
    {
        this.source = source;
        var selected = new JobFolders(include);
        var omitted = new JobFolders(exclude);
        var matched = new bool[include.Length];
        var excluded = new bool[exclude.Length];
        bool Keep(string path, bool image)
        {
            int slash = path.LastIndexOf('/');
            string directory = slash < 0 ? "." : path[..slash];
            int chosen = selected.Find(directory), skip = omitted.Find(directory);
            if (image && chosen >= 0) matched[chosen] = true;
            if (image && skip >= 0) excluded[skip] = true;
            return (include.Length == 0 || chosen >= 0) && skip < 0;
        }

        var frames = new List<BinFrame>();
        var images = new List<BinImage>();
        var frameIndex = new int[source.Frames.Count];
        var imageIndex = new int[source.Images.Count];
        Array.Fill(frameIndex, -1);
        Array.Fill(imageIndex, -1);
        for (int i = 0; i < imageIndex.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var image = source.Images[i];
            if (!Keep(image.Path, true)) continue;
            if (frameIndex[image.Frame] < 0)
            {
                frameIndex[image.Frame] = frames.Count;
                originalFrames.Add(image.Frame);
                frames.Add(source.Frames[image.Frame]);
            }
            imageIndex[i] = images.Count;
            images.Add(image with { Frame = frameIndex[image.Frame] });
        }
        int missing = Array.IndexOf(matched, false), unknown = Array.IndexOf(excluded, false);
        if (missing >= 0)
            throw new InvalidDataException($"No images in selected folder: {include[missing]}");
        if (unknown >= 0)
            throw new InvalidDataException($"No images in excluded folder: {exclude[unknown]}");
        if (images.Count == 0) throw new InvalidDataException("No images remain after filtering the pack.");

        var configs = new List<BinConfig>();
        var mappings = new List<BinMapping>();
        var configIndex = new int[source.Configs.Count];
        var used = new bool[configIndex.Length];
        var partial = new bool[configIndex.Length];
        foreach (var map in source.Mappings)
        {
            token.ThrowIfCancellationRequested();
            if (imageIndex[map.Image] >= 0) used[map.Config] = true;
            else partial[map.Config] = true;
        }
        for (int i = 0; i < configIndex.Length; i++)
        {
            var config = source.Configs[i];
            if (!used[i] && (partial[i] || !Keep(config.Path, false))) continue;
            // 一个 XML 可以同时映射选中和未选图片，拆包后不能把局部映射声明为完整配置。
            configIndex[i] = configs.Count;
            configs.Add(config with { Complete = config.Complete && !partial[i] });
        }
        foreach (var map in source.Mappings)
            if (imageIndex[map.Image] >= 0)
                mappings.Add(map with { Image = imageIndex[map.Image], Config = configIndex[map.Config] });

        Frames = frames;
        Images = images;
        Configs = configs;
        Mappings = mappings;
    }

    public void ReadFrame(int index, Span<byte> destination) => source.ReadFrame(originalFrames[index], destination);
    public void Dispose() { }
}
