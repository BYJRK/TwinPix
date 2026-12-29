using System;
using System.Collections.Generic;

namespace TwinPix.Models;

public sealed record ScanOptions(
    HashAlgorithmKind Algorithm,
    int SimilarityThresholdPercent,
    bool IncludeSubdirectories,
    bool AspectRatioGuard,
    bool CaptureTimeGuard,
    KeepSelectionStrategy KeepStrategy,
    bool UseHashCache,
    int MaxDegreeOfParallelism = 0,
    double MaxAspectRatioRelativeDiff = 0.08);

/// <summary>
/// 用于相似比较的图片特征：哈希类算法使用 <paramref name="Hash"/>，内容识别使用 <paramref name="Embedding"/>。
/// </summary>
public readonly record struct ImageFeature(
    ulong Hash,
    float[]? Embedding = null,
    DateTime? CaptureTime = null);

public sealed record ScannedImageRecord(
    string FilePath,
    string FileName,
    string DirectoryPath,
    string FormatName,
    long FileSizeBytes,
    DateTime LastWriteTimeUtc,
    int Width,
    int Height,
    ulong ExactFileHash,
    ulong PerceptualHash,
    float[]? Embedding = null,
    DateTime? CaptureTime = null)
{
    public long PixelCount => (long)Width * Height;

    public double AspectRatio => Height > 0 ? (double)Width / Height : 1.0;
}

public sealed record DuplicateMatchItem(
    ScannedImageRecord Image,
    bool IsAnchor,
    double SimilarityPercent,
    bool RecommendedKeep);

public sealed record DuplicateGroupResult(
    int GroupIndex,
    IReadOnlyList<DuplicateMatchItem> Items);

public sealed record ScanProgressReport(
    string StageText,
    int ProcessedFiles,
    int TotalFiles,
    int SkippedOrFailedFiles,
    double Fraction = 0.0,
    int CachedFiles = 0);

public sealed record ScanSummaryResult(
    IReadOnlyList<DuplicateGroupResult> Groups,
    int TotalScannedImages,
    int ExactSkippedDecodes,
    int CachedFiles,
    int FailedFiles,
    TimeSpan Elapsed);
