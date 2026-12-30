using System.IO;

namespace FMTextureOptimizer.Converter;

// Added 和 Retained 按最终索引中的来源计数。Replaced 按被替换过至少一个用途的旧图计数。
// SavedBytes 只表示少写的压缩数据，输入文件是否保留由用户决定。
internal readonly record struct MergeStats(int Added, int Reused, int Replaced, int Retained, int Conflicts,
    int Images, int Frames, long EstimatedBytes, long SavedBytes);

internal static class MergeEngine
{
    /// <summary>
    /// 输入按低到高优先级排列。compactWithin 允许在同一包的不同配置之间清理旧版本。
    /// 调用方须保持所有输入可读，直至计划写入完毕。
    /// </summary>
    internal static MergePlan Plan(IReadOnlyList<IBinSource> inputs, bool compactWithin, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (inputs.Count == 0) throw new InvalidDataException("No input packs.");
        var frames = new MergeFrames(inputs.Sum(input => input.Frames.Count));
        var images = new List<BinImage>(inputs.Sum(input => input.Images.Count));
        int configCount = inputs.Sum(input => input.Configs.Count);
        var configs = new List<BinConfig>(configCount);
        var owners = new List<int>(configCount);
        var mappings = new List<BinMapping>(inputs.Sum(input => input.Mappings.Count));
        for (int i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            int imageBase = images.Count, configBase = configs.Count;
            foreach (var image in input.Images)
                images.Add(image with { Frame = image.Frame + frames.Count });
            frames.Add(input);
            foreach (var config in input.Configs)
            {
                owners.Add(i);
                configs.Add(config);
            }
            foreach (var map in input.Mappings)
            {
                token.ThrowIfCancellationRequested();
                mappings.Add(map with { Image = map.Image + imageBase, Config = map.Config + configBase });
            }
        }

        var selection = Select(mappings, images, configs, owners, frames, compactWithin, token);
        int baseline = inputs.Count > 1 || compactWithin ? inputs[0].Images.Count : 0;
        int retained = 0;
        var indices = new int[images.Count];
        int kept = 0;
        for (int i = 0; i < images.Count; i++)
        {
            if (selection.Removed[i]) continue;
            if (i < baseline) retained++;
            indices[i] = kept;
            images[kept++] = images[i];
        }
        images.RemoveRange(kept, images.Count - kept);

        var unique = frames.Compact(images, token);
        int reused = images.Count - unique.Count;
        var paths = ResolvePaths(images, retained, token);
        var disputed = new Dictionary<string, int>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < mappings.Count; i++)
        {
            var map = mappings[i];
            int image = paths.Aliases[indices[map.Image]];
            mappings[i] = map with { Image = image };
            if (selection.Uncertain.Contains(map.Target) && !disputed.TryAdd(map.Target, image) &&
                disputed[map.Target] != image) conflicts.Add(map.Target);
        }
        CompactConfigs(configs, mappings, token);

        var table = unique.Select(frame => frame.Info).ToArray();
        token.ThrowIfCancellationRequested();
        long estimated = BinWriter.EstimateBytes(table, images, configs, mappings);
        long saved = frames.Bytes - table.Sum(frame => (long)frame.Length);
        var stats = new MergeStats(images.Count - paths.Retained, reused, selection.Replaced, paths.Retained,
            conflicts.Count + paths.Conflicts, images.Count, unique.Count, estimated, saved);
        return new MergePlan(unique, images, configs, mappings, stats);
    }

    // FM 按登记顺序选择最后的候选。只有完整配置中同一原始目标、同一可靠语义可以互相替代。
    // 同组的多张候选可能是备用款式，保留整组。没有映射的图片不会进入删除集合。
    private static (bool[] Removed, int Replaced, HashSet<string> Uncertain) Select(List<BinMapping> mappings,
        List<BinImage> images, List<BinConfig> configs, List<int> owners, MergeFrames frames,
        bool compactWithin, CancellationToken token)
    {
        var winners = new Dictionary<string, int>(mappings.Count, StringComparer.Ordinal);
        var alternatives = new Dictionary<(int Config, string Target), int>();
        var uncertain = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < mappings.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var map = mappings[i];
            if (!configs[map.Config].Complete || !ResourceKeys.IsReliable(map.Resource))
                uncertain.Add(map.Target);
            if (winners.TryGetValue(map.Target, out int prior))
            {
                // 只为重复目标记下各配置的首张图。旧包中同一配置的记录可能不连续。
                var previous = mappings[prior];
                alternatives.TryAdd((previous.Config, map.Target), previous.Image);
                if (previous.Resource != map.Resource ||
                    alternatives.TryGetValue((map.Config, map.Target), out int other) && other != map.Image)
                    uncertain.Add(map.Target);
            }
            winners[map.Target] = i;
        }

        int count = 0;
        var used = new bool[images.Count];
        var replaced = new bool[images.Count];
        for (int i = 0; i < mappings.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var map = mappings[i];
            // 当前目标的最后一行必在 i 或其后，尚未被前面保留的行覆盖。
            var winner = mappings[winners[map.Target]];
            // 同内容的不同路径保留关联。以后再次永久合并时，仍能判断这些别名是否已被替换。
            if (map.Config != winner.Config && !uncertain.Contains(map.Target) &&
                (compactWithin || owners[map.Config] != owners[winner.Config]) &&
                !frames.Identical(images[map.Image].Frame, images[winner.Image].Frame))
            {
                replaced[map.Image] = true;
                continue;
            }
            used[map.Image] = true;
            mappings[count++] = map;
        }
        mappings.RemoveRange(count, mappings.Count - count);
        int changes = 0;
        for (int i = 0; i < replaced.Length; i++)
        {
            if (!replaced[i]) continue;
            changes++;
            if (used[i]) replaced[i] = false;
        }
        return (replaced, changes, uncertain);
    }

    // 同路径的新旧图可能各有不同资源引用。路径查找使用最后一张，映射始终按图片序号引用。
    private static (int[] Aliases, int Retained, int Conflicts) ResolvePaths(List<BinImage> images,
        int baseline, CancellationToken token)
    {
        var paths = new Dictionary<string, int>(images.Count, StringComparer.OrdinalIgnoreCase);
        var versions = new Dictionary<(int Path, int Frame), int>();
        var conflicts = new HashSet<int>();
        var latest = new int[images.Count];
        for (int i = images.Count - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var image = images[i];
            if (paths.TryAdd(image.Path, i))
            {
                latest[i] = i;
                continue;
            }
            int winner = paths[image.Path];
            if (images[winner].Frame != image.Frame)
            {
                conflicts.Add(winner);
                var key = (winner, image.Frame);
                winner = versions.TryAdd(key, i) ? i : versions[key];
            }
            latest[i] = winner;
        }

        var aliases = new int[images.Count];
        int count = 0, retained = 0;
        for (int i = 0; i < images.Count; i++)
        {
            if (latest[i] != i) continue;
            if (i < baseline) retained++;
            aliases[i] = count;
            images[count++] = images[i];
        }
        for (int i = 0; i < aliases.Length; i++) aliases[i] = aliases[latest[i]];
        images.RemoveRange(count, images.Count - count);
        return (aliases, retained, conflicts.Count);
    }

    // 重复追加同一补丁时，等图片序号已合并再识别重复行。不同路径的别名、同一 XML
    // 原本就有的重复行和旧配置中未被新配置覆盖的其他用途都保留。
    private static void CompactConfigs(List<BinConfig> configs, List<BinMapping> mappings, CancellationToken token)
    {
        var byPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var latest = new int[configs.Count];
        var repeated = new HashSet<int>();
        for (int i = configs.Count - 1; i >= 0; i--)
        {
            string path = configs[i].Path;
            if (!byPath.TryAdd(path, i)) repeated.Add(byPath[path]);
            latest[i] = byPath[path];
        }
        if (repeated.Count == 0) return;

        var seen = new Dictionary<(int Config, int Image, string Target, ResourceId Resource), int>();
        var used = new bool[configs.Count];
        int start = mappings.Count;
        for (int i = mappings.Count - 1; i >= 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var map = mappings[i];
            int group = latest[map.Config];
            if (repeated.Contains(group))
            {
                var key = (group, map.Image, map.Target, map.Resource);
                if (!seen.TryAdd(key, map.Config) && seen[key] != map.Config) continue;
            }
            used[map.Config] = true;
            mappings[--start] = map;
        }
        mappings.RemoveRange(0, start);
        int count = 0;
        for (int i = 0; i < configs.Count; i++)
        {
            if (!used[i] && latest[i] != i) continue;
            latest[i] = count;
            configs[count++] = configs[i];
        }
        configs.RemoveRange(count, configs.Count - count);
        for (int i = 0; i < mappings.Count; i++)
        {
            var map = mappings[i];
            mappings[i] = map with { Config = latest[map.Config] };
        }
    }
}
