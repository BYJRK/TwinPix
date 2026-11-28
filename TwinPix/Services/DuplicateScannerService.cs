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
public sealed class DuplicateScannerService
{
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
            return new ScanSummaryResult([], candidates.Count, 0, 0, stopwatch.Elapsed);
        }

        int maxParallelism = options.MaxDegreeOfParallelism > 0
            ? options.MaxDegreeOfParallelism
            : Math.Max(1, Environment.ProcessorCount - 1);

        ScanSummaryResult result = options.Algorithm == HashAlgorithmKind.Exact
            ? await RunExactScanAsync(candidates, options, maxParallelism, stopwatch, progress, cancellationToken).ConfigureAwait(false)
            : await RunPerceptualScanAsync(candidates, options, maxParallelism, stopwatch, progress, cancellationToken).ConfigureAwait(false);

        return result;
    }

    private static async Task<ScanSummaryResult> RunExactScanAsync(
        List<CandidateFile> candidates,
        ScanOptions options,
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
            return new ScanSummaryResult([], candidates.Count, skippedBySize, 0, stopwatch.Elapsed);
        }

        var hashedBag = new ConcurrentBag<(CandidateFile File, ulong ExactHash)>();
        int processed = 0;
        int failed = 0;
        long lastReportTicks = 0;

        await Parallel.ForEachAsync(
            sizeColliding,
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
                }
                catch
                {
                    Interlocked.Increment(ref failed);
                }

                int done = Interlocked.Increment(ref processed);
                ReportProgressThrottled(
                    progress,
                    ref lastReportTicks,
                    "正在计算 AVX2 XxHash3 字节指纹…",
                    done,
                    sizeColliding.Count,
                    failed);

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
        return new ScanSummaryResult(groups, candidates.Count, skippedBySize, failed, stopwatch.Elapsed);
    }

    private static async Task<ScanSummaryResult> RunPerceptualScanAsync(
        List<CandidateFile> candidates,
        ScanOptions options,
        int maxParallelism,
        Stopwatch stopwatch,
        IProgress<ScanProgressReport>? progress,
        CancellationToken cancellationToken)
    {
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

            await Parallel.ForEachAsync(
                collidingCandidates,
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
                    }
                    catch
                    {
                        Interlocked.Increment(ref failed);
                    }

                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);

            foreach (var exactBucket in exactHashed.GroupBy(x => (x.File.SizeBytes, x.Hash)))
            {
                List<(CandidateFile File, ulong Hash)> list = exactBucket.ToList();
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
        int decodedCount = 0;
        int totalToDecode = uniqueSizeFiles.Count;
        long lastReportTicks = 0;

        progress?.Report(new ScanProgressReport("正在并行解码图片与计算感知哈希…", 0, totalToDecode, failed));

        await Parallel.ForEachAsync(
            uniqueSizeFiles,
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
                    scannedRecords.Add(CreateRecord(workItem.Rep, width, height, formatName, workItem.ExactHash, pHash));

                    if (workItem.Duplicates is not null)
                    {
                        foreach (CandidateFile dup in workItem.Duplicates)
                        {
                            scannedRecords.Add(CreateRecord(dup, width, height, formatName, workItem.ExactHash, pHash));
                        }
                    }
                }
                else
                {
                    int failDelta = 1 + (workItem.Duplicates?.Count ?? 0);
                    Interlocked.Add(ref failed, failDelta);
                }

                int current = Interlocked.Increment(ref decodedCount);
                ReportProgressThrottled(
                    progress,
                    ref lastReportTicks,
                    "正在并行解码图片与计算感知哈希…",
                    current,
                    totalToDecode,
                    Volatile.Read(ref failed));

                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        // 第三阶段：按推荐保留优先级排序 + SIMD (AVX2 VPXOR + POPCNT) 锚点聚类分组
        progress?.Report(new ScanProgressReport("正在执行 SIMD 特征比对与重复分组…", totalToDecode, totalToDecode, failed));

        List<DuplicateGroupResult> groups = await Task.Run(
            () => ClusterPerceptualMatches(scannedRecords.ToList(), options, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        stopwatch.Stop();
        return new ScanSummaryResult(groups, candidates.Count, exactSkippedDecodes, failed, stopwatch.Elapsed);
    }

    private static List<DuplicateGroupResult> ClusterPerceptualMatches(
        List<ScannedImageRecord> records,
        ScanOptions options,
        CancellationToken cancellationToken)
    {
        int n = records.Count;
        if (n < 2)
        {
            return [];
        }

        // 先按推荐保留策略排序，使得每组第一个未分配元素天然就是综合质量最优的基准图（Anchor）
        records.Sort((a, b) => KeepRecommendationHelper.CompareKeepPriority(a, b, options.KeepStrategy));

        int maxDistance = SimdImageHasher.ThresholdPercentToMaxDistance(options.SimilarityThresholdPercent);
        ulong[] hashes = new ulong[n];
        for (int i = 0; i < n; i++)
        {
            hashes[i] = records[i].PerceptualHash;
        }

        byte[] assigned = new byte[n];
        int[] matchedIndices = new int[n];
        var groups = new List<DuplicateGroupResult>();
        int groupNumber = 1;

        for (int i = 0; i < n - 1; i++)
        {
            if ((i & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (assigned[i] != 0)
            {
                continue;
            }

            ScannedImageRecord anchor = records[i];
            SimdImageHasher.FindMatchesWithinDistance(
                hashes[i],
                hashes,
                assigned,
                i + 1,
                maxDistance,
                matchedIndices,
                out int rawMatchCount);

            if (rawMatchCount == 0)
            {
                continue;
            }

            List<DuplicateMatchItem>? groupItems = null;

            for (int m = 0; m < rawMatchCount; m++)
            {
                int candidateIdx = matchedIndices[m];
                ScannedImageRecord candidate = records[candidateIdx];

                if (options.AspectRatioGuard && !IsAspectRatioCompatible(anchor, candidate, options.MaxAspectRatioRelativeDiff))
                {
                    continue;
                }

                if (groupItems is null)
                {
                    assigned[i] = 1;
                    groupItems =
                    [
                        new DuplicateMatchItem(
                            Image: anchor,
                            IsAnchor: true,
                            HammingDistance: 0,
                            SimilarityPercent: 100.0,
                            RecommendedKeep: true)
                    ];
                }

                assigned[candidateIdx] = 1;
                int dist = SimdImageHasher.HammingDistance(anchor.PerceptualHash, candidate.PerceptualHash);
                double sim = SimdImageHasher.DistanceToSimilarityPercent(dist);

                groupItems.Add(new DuplicateMatchItem(
                    Image: candidate,
                    IsAnchor: false,
                    HammingDistance: dist,
                    SimilarityPercent: sim,
                    RecommendedKeep: false));
            }

            if (groupItems is { Count: >= 2 })
            {
                groups.Add(new DuplicateGroupResult(groupNumber++, groupItems));
            }
        }

        return groups;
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
        int failed)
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
                progress.Report(new ScanProgressReport(stage, current, total, failed));
            }
        }
    }
}
