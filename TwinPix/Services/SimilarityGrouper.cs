using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics.Tensors;
using System.Threading;
using System.Threading.Tasks;
using TwinPix.Models;

namespace TwinPix.Services;

/// <summary>
/// 按相似程度将图片划分为组。从最相似的一对开始逐步合并，并限制组内任意两张图片的差异，
/// 避免相似图片被不够接近的组抢先归入。分组结果与保留策略无关，保留策略仅决定组内的排序与推荐项。
/// </summary>
public static class SimilarityGrouper
{
    // 组内差异允许略高于阈值：过严会漏掉与部分成员相似的图片，不加限制则会把不相干的图片逐级串联到一起
    private const double GroupToleranceFactor = 1.25;

    private static readonly TimeSpan MaxCaptureTimeGap = TimeSpan.FromHours(1);

    public static List<DuplicateGroupResult> Group(
        List<ScannedImageRecord> records,
        ScanOptions options,
        CancellationToken cancellationToken)
    {
        return options.Algorithm == HashAlgorithmKind.DinoV2
            ? GroupByContent(records, options, cancellationToken)
            : GroupByHash(records, options, cancellationToken);
    }

    /// <summary>
    /// 计算两张图片的相似度百分比，两者须来自同一次扫描。
    /// </summary>
    public static double GetSimilarityPercent(ScannedImageRecord a, ScannedImageRecord b)
    {
        return a.Embedding is { } left && b.Embedding is { } right
            ? Math.Clamp(TensorPrimitives.Dot(left, right) * 100.0, 0.0, 100.0)
            : SimdImageHasher.DistanceToSimilarityPercent(SimdImageHasher.HammingDistance(a.PerceptualHash, b.PerceptualHash));
    }

    private static List<DuplicateGroupResult> GroupByHash(
        List<ScannedImageRecord> records,
        ScanOptions options,
        CancellationToken cancellationToken)
    {
        // 哈希与宽高比都相同的图片必然同组，先折叠为一个节点，避免大量相同图片产生平方级的配对
        List<ScannedImageRecord>[] nodes = records
            .GroupBy(r => (r.PerceptualHash, r.AspectRatio))
            .OrderBy(g => g.Key.PerceptualHash)
            .ThenBy(g => g.Key.AspectRatio)
            .Select(g => g.ToList())
            .ToArray();

        ulong[] hashes = nodes.Select(n => n[0].PerceptualHash).ToArray();
        int maxDistance = SimdImageHasher.ThresholdPercentToMaxDistance(options.SimilarityThresholdPercent);
        int maxGroupDistance = (int)(maxDistance * GroupToleranceFactor);

        var pairsByDistance = new List<(int Left, int Right)>[maxDistance + 1];
        for (int d = 0; d <= maxDistance; d++)
        {
            pairsByDistance[d] = [];
        }

        int[] matches = new int[nodes.Length];
        for (int i = 0; i < nodes.Length - 1; i++)
        {
            if ((i & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            SimdImageHasher.FindMatchesWithinDistance(hashes[i], hashes, i + 1, maxDistance, matches, out int matchCount);
            foreach (int j in matches.AsSpan(0, matchCount))
            {
                if (IsAspectRatioCompatible(i, j))
                {
                    pairsByDistance[SimdImageHasher.HammingDistance(hashes[i], hashes[j])].Add((i, j));
                }
            }
        }

        return BuildGroups(
            nodes,
            pairsByDistance.SelectMany(pairs => pairs),
            (a, b) => SimdImageHasher.HammingDistance(hashes[a], hashes[b]) <= maxGroupDistance && IsAspectRatioCompatible(a, b),
            options,
            cancellationToken);

        bool IsAspectRatioCompatible(int a, int b)
        {
            if (!options.AspectRatioGuard)
            {
                return true;
            }

            double ratioA = nodes[a][0].AspectRatio;
            double ratioB = nodes[b][0].AspectRatio;
            double maxRatio = Math.Max(ratioA, ratioB);
            return maxRatio <= 0.0 || Math.Abs(ratioA - ratioB) / maxRatio <= options.MaxAspectRatioRelativeDiff;
        }
    }

    private static List<DuplicateGroupResult> GroupByContent(
        List<ScannedImageRecord> records,
        ScanOptions options,
        CancellationToken cancellationToken)
    {
        // 字节完全相同的副本折叠为一个节点；未参与字节校验的图片大小各不相同，不会误合并
        List<ScannedImageRecord>[] nodes = records
            .GroupBy(r => (r.ExactFileHash, r.FileSizeBytes))
            .Select(g => g.OrderBy(r => r.FilePath, StringComparer.Ordinal).ToList())
            .OrderBy(g => g[0].FilePath, StringComparer.Ordinal)
            .ToArray();

        float[][] embeddings = nodes.Select(n => n[0].Embedding!).ToArray();
        DateTime?[] captureTimes = nodes.Select(n => n[0].CaptureTime).ToArray();
        double minSimilarity = options.SimilarityThresholdPercent / 100.0;
        double minGroupSimilarity = 1.0 - ((1.0 - minSimilarity) * GroupToleranceFactor);

        var pairBatches = new ConcurrentBag<List<(int Left, int Right, float Similarity)>>();
        Parallel.For(
            0,
            nodes.Length,
            new ParallelOptions { CancellationToken = cancellationToken },
            () => new List<(int Left, int Right, float Similarity)>(),
            (i, _, pairs) =>
            {
                for (int j = i + 1; j < embeddings.Length; j++)
                {
                    float similarity = TensorPrimitives.Dot(embeddings[i], embeddings[j]);
                    if (similarity >= minSimilarity && IsCaptureTimeCompatible(i, j))
                    {
                        pairs.Add((i, j, similarity));
                    }
                }

                return pairs;
            },
            pairBatches.Add);

        (int Left, int Right, float Similarity)[] orderedPairs = pairBatches.SelectMany(pairs => pairs).ToArray();
        Array.Sort(orderedPairs, static (a, b) =>
        {
            int cmp = b.Similarity.CompareTo(a.Similarity);
            cmp = cmp != 0 ? cmp : a.Left.CompareTo(b.Left);
            return cmp != 0 ? cmp : a.Right.CompareTo(b.Right);
        });

        return BuildGroups(
            nodes,
            orderedPairs.Select(p => (p.Left, p.Right)),
            (a, b) => TensorPrimitives.Dot(embeddings[a], embeddings[b]) >= minGroupSimilarity && IsCaptureTimeCompatible(a, b),
            options,
            cancellationToken);

        // 缺少拍摄时间（如聊天软件转发的图片）时不作限制
        bool IsCaptureTimeCompatible(int a, int b)
            => !options.CaptureTimeGuard
                || captureTimes[a] is not { } timeA
                || captureTimes[b] is not { } timeB
                || (timeA - timeB).Duration() <= MaxCaptureTimeGap;
    }

    private static List<DuplicateGroupResult> BuildGroups(
        List<ScannedImageRecord>[] nodes,
        IEnumerable<(int Left, int Right)> pairsByCloseness,
        Func<int, int, bool> canShareGroup,
        ScanOptions options,
        CancellationToken cancellationToken)
    {
        int[] clusterOf = Enumerable.Range(0, nodes.Length).ToArray();
        List<int>[] clusters = clusterOf.Select(i => new List<int> { i }).ToArray();

        foreach ((int left, int right) in pairsByCloseness)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<int> target = clusters[clusterOf[left]];
            List<int> source = clusters[clusterOf[right]];
            if (ReferenceEquals(target, source) || !target.TrueForAll(a => source.TrueForAll(b => canShareGroup(a, b))))
            {
                continue;
            }

            int targetId = clusterOf[left];
            foreach (int node in source)
            {
                clusterOf[node] = targetId;
            }

            target.AddRange(source);
            source.Clear();
        }

        Comparison<ScannedImageRecord> byKeepPriority = (a, b) => KeepRecommendationHelper.CompareKeepPriority(a, b, options.KeepStrategy);
        var groups = new List<List<ScannedImageRecord>>();
        foreach (List<int> cluster in clusters)
        {
            List<ScannedImageRecord> images = cluster.SelectMany(node => nodes[node]).ToList();
            if (images.Count >= 2)
            {
                images.Sort(byKeepPriority);
                groups.Add(images);
            }
        }

        groups.Sort((a, b) => byKeepPriority(a[0], b[0]));
        return groups.Select((images, index) => CreateGroup(index + 1, images)).ToList();
    }

    private static DuplicateGroupResult CreateGroup(int groupIndex, List<ScannedImageRecord> images)
    {
        ScannedImageRecord anchor = images[0];
        List<DuplicateMatchItem> items = images
            .Select((image, index) => new DuplicateMatchItem(
                Image: image,
                IsAnchor: index == 0,
                SimilarityPercent: index == 0 ? 100.0 : GetSimilarityPercent(anchor, image),
                RecommendedKeep: index == 0))
            .ToList();

        return new DuplicateGroupResult(groupIndex, items);
    }
}
