using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TwinPix.Models;

namespace TwinPix.Services;

/// <summary>
/// 多线程高吞吐图片扫描、字节预折叠去重与 SIMD 聚类服务。
/// </summary>
public sealed class DuplicateScannerService(HashCacheService hashCache)
{
    // 多线程解码时，每张图片的固定开销（打开文件、解析文件头等）实测约等于多处理 2 MB 数据
    private const long DecodeOverheadBytes = 2 * 1024 * 1024;

    private readonly record struct CandidateFile(
        string FullPath,
        long SizeBytes,
        DateTime LastWriteUtc);

    public async Task<ScanSummaryResult> ScanAsync(
        IReadOnlyList<string> inputPaths,
        ScanOptions options,
        IProgress<ScanProgressReport>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        MagickImageService.EnsureInitialized();

        progress?.Report(new ScanProgressReport("正在枚举候选图片文件…", 0, 0, 0));

        List<CandidateFile> candidates = await Task.Run(
            () => EnumerateCandidateFiles(inputPaths, options.IncludeSubdirectories, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        if (candidates.Count < 2)
        {
            stopwatch.Stop();
            return new ScanSummaryResult([], candidates.Count, 0, 0, 0, stopwatch.Elapsed);
        }

        int maxParallelism = options.MaxDegreeOfParallelism > 0
            ? options.MaxDegreeOfParallelism
            : Math.Max(1, Environment.ProcessorCount - 1);

        using HashCacheSession? cache = options.UseHashCache
            ? await Task.Run(() => hashCache.TryOpen(options.Algorithm), cancellationToken).ConfigureAwait(false)
            : null;

        ScanSummaryResult result = options.Algorithm == HashAlgorithmKind.Exact
            ? await RunExactScanAsync(candidates, options, cache, maxParallelism, stopwatch, progress, cancellationToken).ConfigureAwait(false)
            : await RunPerceptualScanAsync(candidates, options, cache, maxParallelism, stopwatch, progress, cancellationToken).ConfigureAwait(false);

        return result;
    }

    private static async Task<ScanSummaryResult> RunExactScanAsync(
        List<CandidateFile> candidates,
        ScanOptions options,
        HashCacheSession? cache,
        int maxParallelism,
        Stopwatch stopwatch,
        IProgress<ScanProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        // 第一步：按文件字节大小预分桶，唯一大小的文件绝不可能是字节级完全重复，直接跳过读取！
        List<CandidateFile> sizeColliding = candidates
            .GroupBy(c => c.SizeBytes)
            .Where(g => g.Count() >= 2)
            .SelectMany(g => g)
            .ToList();

        int skippedBySize = candidates.Count - sizeColliding.Count;
        if (sizeColliding.Count < 2)
        {
            stopwatch.Stop();
            return new ScanSummaryResult([], candidates.Count, skippedBySize, 0, 0, stopwatch.Elapsed);
        }

        Dictionary<string, CachedImage> cached = await LoadCachedAsync(cache, sizeColliding, cancellationToken).ConfigureAwait(false);
        var hashedBag = new ConcurrentBag<(CandidateFile File, ulong ExactHash)>();
        List<CandidateFile> filesToHash = TakeCachedExactHashes(sizeColliding, cached, hashedBag);
        int cachedCount = hashedBag.Count;
        int processed = 0;
        int failed = 0;
        long lastReportTicks = 0;
        long processedWork = 0;
        long totalWork = filesToHash.Sum(f => f.SizeBytes);

        await Parallel.ForEachAsync(
            filesToHash,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = maxParallelism,
                CancellationToken = cancellationToken
            },
            (candidate, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    ulong xxHash = SimdImageHasher.ComputeFileXxHash3(candidate.FullPath);
                    hashedBag.Add((candidate, xxHash));
                    cache?.StoreExact(candidate.FullPath, candidate.SizeBytes, candidate.LastWriteUtc, xxHash);
                }
                catch
                {
                    Interlocked.Increment(ref failed);
                }

                long doneWork = Interlocked.Add(ref processedWork, candidate.SizeBytes);
                int done = Interlocked.Increment(ref processed);
                ReportProgressThrottled(
                    progress,
                    ref lastReportTicks,
                    "正在计算 AVX2 XxHash3 字节指纹…",
                    done,
                    filesToHash.Count,
                    failed,
                    (double)doneWork / totalWork,
                    cachedCount);

                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        // 第二步：仅对真正发生 (FileSize, XxHash3) 完全命中重复的文件组读取图片头信息以获取分辨率
        var duplicateBuckets = hashedBag
            .GroupBy(x => (x.File.SizeBytes, x.ExactHash))
            .Where(g => g.Count() >= 2)
            .ToList();

        var groups = new List<DuplicateGroupResult>(duplicateBuckets.Count);
        int groupIdx = 1;

        foreach (var bucket in duplicateBuckets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 相同字节内容的文件分辨率必然一致，只需对组内第一张成功读取文件头即可复用给整组！
            int sharedWidth = 0;
            int sharedHeight = 0;
            string sharedFormat = string.Empty;

            foreach (var entry in bucket)
            {
                if (MagickImageService.TryReadImageHeader(entry.File.FullPath, out sharedWidth, out sharedHeight, out sharedFormat))
                {
                    break;
                }
            }

            if (sharedWidth <= 0 || sharedHeight <= 0)
            {
                continue;
            }

            List<ScannedImageRecord> records = bucket
                .Select(entry => CreateRecord(entry.File, sharedWidth, sharedHeight, sharedFormat, entry.ExactHash, entry.ExactHash))
                .ToList();

            records.Sort((a, b) => KeepRecommendationHelper.CompareKeepPriority(a, b, options.KeepStrategy));

            var matchItems = new List<DuplicateMatchItem>(records.Count);
            for (int i = 0; i < records.Count; i++)
            {
                matchItems.Add(new DuplicateMatchItem(
                    Image: records[i],
                    IsAnchor: i == 0,
                    HammingDistance: 0,
                    SimilarityPercent: 100.0,
                    RecommendedKeep: i == 0));
            }

            groups.Add(new DuplicateGroupResult(groupIdx++, matchItems));
        }

        // 将文件总体积更大的重复组排在前面，方便优先释放更多空间
        groups = groups
            .OrderByDescending(g => g.Items.Skip(1).Sum(i => i.Image.FileSizeBytes))
            .Select((g, index) => g with { GroupIndex = index + 1 })
            .ToList();

        stopwatch.Stop();
        return new ScanSummaryResult(groups, candidates.Count, skippedBySize, cachedCount, failed, stopwatch.Elapsed);
    }

    private static async Task<ScanSummaryResult> RunPerceptualScanAsync(
        List<CandidateFile> candidates,
        ScanOptions options,
        HashCacheSession? cache,
        int maxParallelism,
        Stopwatch stopwatch,
        IProgress<ScanProgressReport>? progress,
        CancellationToken cancellationToken)
    {
        Dictionary<string, CachedImage> cached = await LoadCachedAsync(cache, candidates, cancellationToken).ConfigureAwait(false);

        // 第一阶段：对相同字节大小的文件先做 XxHash3 预折叠，完全相同的字节副本只解码 1 次像素！
        var sizeGroups = candidates.GroupBy(c => c.SizeBytes).ToList();
        var uniqueSizeFiles = new List<(CandidateFile Rep, List<CandidateFile>? Duplicates, ulong ExactHash)>(candidates.Count);
        var collidingCandidates = new List<CandidateFile>();

        foreach (var group in sizeGroups)
        {
            if (group.Count() == 1)
            {
                uniqueSizeFiles.Add((group.First(), null, 0UL));
            }
            else
            {
                collidingCandidates.AddRange(group);
            }
        }

        int failed = 0;
        int exactSkippedDecodes = 0;

        if (collidingCandidates.Count > 0)
        {
            progress?.Report(new ScanProgressReport("正在预筛相同大小的文件副本…", 0, collidingCandidates.Count, 0));
            var exactHashed = new ConcurrentBag<(CandidateFile File, ulong Hash)>();
            List<CandidateFile> filesToHash = TakeCachedExactHashes(collidingCandidates, cached, exactHashed);

            await Parallel.ForEachAsync(
                filesToHash,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = maxParallelism,
                    CancellationToken = cancellationToken
                },
                (file, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        ulong h = SimdImageHasher.ComputeFileXxHash3(file.FullPath);
                        exactHashed.Add((file, h));
                        cache?.StoreExact(file.FullPath, file.SizeBytes, file.LastWriteUtc, h);
                    }
                    catch
                    {
                        Interlocked.Increment(ref failed);
                    }

                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);

            foreach (var exactBucket in exactHashed.GroupBy(x => (x.File.SizeBytes, x.Hash)))
            {
                // 内容相同的副本中只要有一份已缓存感知哈希，就以它为代表，整组都无需解码
                List<(CandidateFile File, ulong Hash)> list = exactBucket
                    .OrderByDescending(x => HasPerceptualHash(x.File))
                    .ToList();
                CandidateFile rep = list[0].File;
                List<CandidateFile>? extras = list.Count > 1
                    ? list.Skip(1).Select(x => x.File).ToList()
                    : null;

                if (extras is not null)
                {
                    exactSkippedDecodes += extras.Count;
                }

                uniqueSizeFiles.Add((rep, extras, list[0].Hash));
            }
        }

        // 第二阶段：多线程并行解码代表图像并计算 SIMD 64-bit 感知哈希
        var scannedRecords = new ConcurrentBag<ScannedImageRecord>();
        var filesToDecode = new List<(CandidateFile Rep, List<CandidateFile>? Duplicates, ulong ExactHash)>(uniqueSizeFiles.Count);

        foreach (var workItem in uniqueSizeFiles)
        {
            if (cached.TryGetValue(workItem.Rep.FullPath, out CachedImage entry) && entry.PerceptualHash is { } hash)
            {
                AddRecords(workItem, entry.Width, entry.Height, entry.FormatName, hash);
            }
            else
            {
                filesToDecode.Add(workItem);
            }
        }

        int cachedCount = scannedRecords.Count;
        int decodedCount = 0;
        int totalToDecode = filesToDecode.Count;
        long lastReportTicks = 0;
        long processedWork = 0;
        long totalWork = filesToDecode.Sum(f => EstimateDecodeWork(f.Rep.SizeBytes));

        progress?.Report(new ScanProgressReport("正在并行解码图片与计算感知哈希…", 0, totalToDecode, failed, CachedFiles: cachedCount));

        await Parallel.ForEachAsync(
            filesToDecode,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = maxParallelism,
                CancellationToken = cancellationToken
            },
            (workItem, ct) =>
            {
                ct.ThrowIfCancellationRequested();

                if (MagickImageService.TryComputeImageHash(
                    workItem.Rep.FullPath,
                    options.Algorithm,
                    out int width,
                    out int height,
                    out string formatName,
                    out ulong pHash))
                {
                    AddRecords(workItem, width, height, formatName, pHash);
                }
                else
                {
                    int failDelta = 1 + (workItem.Duplicates?.Count ?? 0);
                    Interlocked.Add(ref failed, failDelta);
                }

                long doneWork = Interlocked.Add(ref processedWork, EstimateDecodeWork(workItem.Rep.SizeBytes));
                int current = Interlocked.Increment(ref decodedCount);
                ReportProgressThrottled(
                    progress,
                    ref lastReportTicks,
                    "正在并行解码图片与计算感知哈希…",
                    current,
                    totalToDecode,
                    Volatile.Read(ref failed),
                    (double)doneWork / totalWork,
                    cachedCount);

                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        // 第三阶段：SIMD (AVX2 VPXOR + POPCNT) 两两比对，再按相似程度由高到低合并分组
        progress?.Report(new ScanProgressReport("正在执行 SIMD 特征比对与重复分组…", totalToDecode, totalToDecode, failed, 1.0, cachedCount));

        List<DuplicateGroupResult> groups = await Task.Run(
            () => ClusterPerceptualMatches(scannedRecords.ToList(), options, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        stopwatch.Stop();
        return new ScanSummaryResult(groups, candidates.Count, exactSkippedDecodes, cachedCount, failed, stopwatch.Elapsed);

        bool HasPerceptualHash(CandidateFile file)
            => cached.TryGetValue(file.FullPath, out CachedImage entry) && entry.PerceptualHash is not null;

        void AddRecords(
            (CandidateFile Rep, List<CandidateFile>? Duplicates, ulong ExactHash) workItem,
            int width,
            int height,
            string formatName,
            ulong hash)
        {
            AddRecord(workItem.Rep);
            foreach (CandidateFile dup in workItem.Duplicates ?? [])
            {
                AddRecord(dup);
            }

            void AddRecord(CandidateFile file)
            {
                scannedRecords.Add(CreateRecord(file, width, height, formatName, workItem.ExactHash, hash));
                if (cache is not null && !HasPerceptualHash(file))
                {
                    cache.StorePerceptual(file.FullPath, file.SizeBytes, file.LastWriteUtc, width, height, formatName, hash);
                }
            }
        }
    }

    private static async Task<Dictionary<string, CachedImage>> LoadCachedAsync(
        HashCacheSession? cache,
        List<CandidateFile> files,
        CancellationToken cancellationToken)
    {
        if (cache is null)
        {
            return [];
        }

        return await Task.Run(
            () => cache.Load(files.Select(f => (f.FullPath, f.SizeBytes, f.LastWriteUtc)), cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 将已缓存的字节指纹直接加入结果，返回仍需读取文件计算的部分。
    /// </summary>
    private static List<CandidateFile> TakeCachedExactHashes(
        List<CandidateFile> files,
        Dictionary<string, CachedImage> cached,
        ConcurrentBag<(CandidateFile, ulong)> hashed)
    {
        var remaining = new List<CandidateFile>(files.Count);
        foreach (CandidateFile file in files)
        {
            if (cached.TryGetValue(file.FullPath, out CachedImage entry) && entry.ExactHash is { } hash)
            {
                hashed.Add((file, hash));
            }
            else
            {
                remaining.Add(file);
            }
        }

        return remaining;
    }

    // 进度按预估工作量而非张数推进，避免大图集中在后半段时进度条越走越慢
    private static long EstimateDecodeWork(long sizeBytes) => sizeBytes + DecodeOverheadBytes;

    /// <summary>
    /// 从最相似的一对开始逐步合并，并限制组内任意两张图片的差异，避免相似图片被不够接近的组抢先归入。
    /// 分组结果与保留策略无关，保留策略仅决定组内的排序与推荐项。
    /// </summary>
    private static List<DuplicateGroupResult> ClusterPerceptualMatches(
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

        int maxDistance = SimdImageHasher.ThresholdPercentToMaxDistance(options.SimilarityThresholdPercent);
        List<(int Left, int Right)>[] pairsByDistance = FindSimilarPairs(nodes, maxDistance, options, cancellationToken);

        // 组内差异允许略高于阈值：过严会漏掉与部分成员相似的图片，不加限制则会把不相干的图片逐级串联到一起
        int maxGroupDistance = maxDistance * 5 / 4;
        int[] clusterOf = Enumerable.Range(0, nodes.Length).ToArray();
        List<int>[] clusters = clusterOf.Select(i => new List<int> { i }).ToArray();

        foreach (List<(int Left, int Right)> pairs in pairsByDistance)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach ((int left, int right) in pairs)
            {
                List<int> target = clusters[clusterOf[left]];
                List<int> source = clusters[clusterOf[right]];
                if (ReferenceEquals(target, source) || !CanMerge(target, source))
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
        return groups.Select((images, index) => CreatePerceptualGroup(index + 1, images)).ToList();

        bool CanMerge(List<int> first, List<int> second)
        {
            foreach (int a in first)
            {
                foreach (int b in second)
                {
                    if (SimdImageHasher.HammingDistance(nodes[a][0].PerceptualHash, nodes[b][0].PerceptualHash) > maxGroupDistance
                        || (options.AspectRatioGuard && !IsAspectRatioCompatible(nodes[a][0], nodes[b][0], options.MaxAspectRatioRelativeDiff)))
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }

    /// <summary>
    /// 找出所有达到阈值的节点对，按汉明距离分桶返回。
    /// </summary>
    private static List<(int Left, int Right)>[] FindSimilarPairs(
        List<ScannedImageRecord>[] nodes,
        int maxDistance,
        ScanOptions options,
        CancellationToken cancellationToken)
    {
        var pairsByDistance = new List<(int Left, int Right)>[maxDistance + 1];
        for (int d = 0; d <= maxDistance; d++)
        {
            pairsByDistance[d] = [];
        }

        ulong[] hashes = nodes.Select(n => n[0].PerceptualHash).ToArray();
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
                if (!options.AspectRatioGuard || IsAspectRatioCompatible(nodes[i][0], nodes[j][0], options.MaxAspectRatioRelativeDiff))
                {
                    pairsByDistance[SimdImageHasher.HammingDistance(hashes[i], hashes[j])].Add((i, j));
                }
            }
        }

        return pairsByDistance;
    }

    private static DuplicateGroupResult CreatePerceptualGroup(int groupIndex, List<ScannedImageRecord> images)
    {
        ScannedImageRecord anchor = images[0];
        List<DuplicateMatchItem> items = images
            .Select((image, index) =>
            {
                int distance = SimdImageHasher.HammingDistance(anchor.PerceptualHash, image.PerceptualHash);
                return new DuplicateMatchItem(
                    Image: image,
                    IsAnchor: index == 0,
                    HammingDistance: distance,
                    SimilarityPercent: SimdImageHasher.DistanceToSimilarityPercent(distance),
                    RecommendedKeep: index == 0);
            })
            .ToList();

        return new DuplicateGroupResult(groupIndex, items);
    }

    private static bool IsAspectRatioCompatible(
        ScannedImageRecord a,
        ScannedImageRecord b,
        double maxRelativeDiff)
    {
        double ratioA = a.AspectRatio;
        double ratioB = b.AspectRatio;
        double maxRatio = Math.Max(ratioA, ratioB);
        if (maxRatio <= 0.0)
        {
            return true;
        }

        return Math.Abs(ratioA - ratioB) / maxRatio <= maxRelativeDiff;
    }

    private static ScannedImageRecord CreateRecord(
        CandidateFile file,
        int width,
        int height,
        string formatName,
        ulong exactHash,
        ulong perceptualHash)
    {
        return new ScannedImageRecord(
            FilePath: file.FullPath,
            FileName: Path.GetFileName(file.FullPath),
            DirectoryPath: Path.GetDirectoryName(file.FullPath) ?? string.Empty,
            FormatName: formatName,
            FileSizeBytes: file.SizeBytes,
            LastWriteTimeUtc: file.LastWriteUtc,
            Width: width,
            Height: height,
            ExactFileHash: exactHash,
            PerceptualHash: perceptualHash);
    }

    private static List<CandidateFile> EnumerateCandidateFiles(
        IReadOnlyList<string> inputPaths,
        bool includeSubdirectories,
        CancellationToken cancellationToken)
    {
        StringComparer pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var seenPaths = new HashSet<string>(pathComparer);
        var results = new List<CandidateFile>(1024);

        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = includeSubdirectories,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline,
            BufferSize = 65536
        };

        foreach (string rawInput in inputPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawInput))
            {
                continue;
            }

            string fullInput;
            try
            {
                fullInput = Path.GetFullPath(rawInput);
            }
            catch
            {
                continue;
            }

            if (File.Exists(fullInput))
            {
                if (ImageFormatCatalog.IsSupportedImageFile(fullInput) && seenPaths.Add(fullInput))
                {
                    try
                    {
                        var info = new FileInfo(fullInput);
                        if (info.Length > 0)
                        {
                            results.Add(new CandidateFile(fullInput, info.Length, info.LastWriteTimeUtc));
                        }
                    }
                    catch
                    {
                        // 忽略无法读取的文件
                    }
                }
            }
            else if (Directory.Exists(fullInput))
            {
                var enumerable = new FileSystemEnumerable<CandidateFile>(
                    fullInput,
                    static (ref FileSystemEntry entry) => new CandidateFile(
                        entry.ToFullPath(),
                        entry.Length,
                        entry.LastWriteTimeUtc.UtcDateTime),
                    enumOptions)
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                        !entry.IsDirectory
                        && entry.Length > 0
                        && ImageFormatCatalog.IsSupportedImageFile(entry.FileName.ToString())
                };

                foreach (CandidateFile item in enumerable)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (seenPaths.Add(item.FullPath))
                    {
                        results.Add(item);
                    }
                }
            }
        }

        return results;
    }

    private static void ReportProgressThrottled(
        IProgress<ScanProgressReport>? progress,
        ref long lastReportTicks,
        string stage,
        int current,
        int total,
        int failed,
        double fraction,
        int cachedFiles)
    {
        if (progress is null)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        long prev = Volatile.Read(ref lastReportTicks);
        double elapsedMs = (now - prev) * 1000.0 / Stopwatch.Frequency;

        if (current == total || elapsedMs >= 60.0)
        {
            if (Interlocked.CompareExchange(ref lastReportTicks, now, prev) == prev || current == total)
            {
                progress.Report(new ScanProgressReport(stage, current, total, failed, fraction, cachedFiles));
            }
        }
    }
}
