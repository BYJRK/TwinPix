using System;
using TwinPix.Models;

namespace TwinPix.Services;

public static class KeepRecommendationHelper
{
    /// <summary>
    /// 比较两张图片在“推荐保留”中的先后顺序。返回值 &lt; 0 表示 left 更值得保留（排在更前面）。
    /// </summary>
    public static int CompareKeepPriority(
        ScannedImageRecord left,
        ScannedImageRecord right,
        KeepSelectionStrategy strategy)
    {
        if (ReferenceEquals(left, right))
        {
            return 0;
        }

        int cmp = strategy switch
        {
            KeepSelectionStrategy.HighestResolutionThenLargerSize => CompareResolutionThenSize(left, right, preferLargerFile: true),
            KeepSelectionStrategy.HighestResolutionThenSmallerSize => CompareResolutionThenSize(left, right, preferLargerFile: false),
            KeepSelectionStrategy.SmallestFileSize => CompareSmallestSizeFirst(left, right),
            KeepSelectionStrategy.OldestModifiedTime => CompareOldestFirst(left, right),
            _ => CompareResolutionThenSize(left, right, preferLargerFile: true)
        };

        if (cmp != 0)
        {
            return cmp;
        }

        // 兜底决胜：不带“副本/copy/(1)”命名的原始文件优先 -> 修改时间更早优先 -> 路径更短优先 -> 字典序
        int copyPenaltyCmp = LooksLikeCopyName(left.FileName).CompareTo(LooksLikeCopyName(right.FileName));
        if (copyPenaltyCmp != 0)
        {
            return copyPenaltyCmp;
        }

        int timeCmp = left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc);
        if (timeCmp != 0)
        {
            return timeCmp;
        }

        int lenCmp = left.FilePath.Length.CompareTo(right.FilePath.Length);
        return lenCmp != 0
            ? lenCmp
            : string.Compare(left.FilePath, right.FilePath, StringComparison.OrdinalIgnoreCase);
    }

    private static int CompareResolutionThenSize(
        ScannedImageRecord left,
        ScannedImageRecord right,
        bool preferLargerFile)
    {
        int pixelCmp = right.PixelCount.CompareTo(left.PixelCount);
        if (pixelCmp != 0)
        {
            return pixelCmp;
        }

        return preferLargerFile
            ? right.FileSizeBytes.CompareTo(left.FileSizeBytes)
            : left.FileSizeBytes.CompareTo(right.FileSizeBytes);
    }

    private static int CompareSmallestSizeFirst(ScannedImageRecord left, ScannedImageRecord right)
    {
        int sizeCmp = left.FileSizeBytes.CompareTo(right.FileSizeBytes);
        return sizeCmp != 0 ? sizeCmp : right.PixelCount.CompareTo(left.PixelCount);
    }

    private static int CompareOldestFirst(ScannedImageRecord left, ScannedImageRecord right)
    {
        int timeCmp = left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc);
        if (timeCmp != 0)
        {
            return timeCmp;
        }

        int pixelCmp = right.PixelCount.CompareTo(left.PixelCount);
        return pixelCmp != 0 ? pixelCmp : right.FileSizeBytes.CompareTo(left.FileSizeBytes);
    }

    private static int LooksLikeCopyName(string fileName)
    {
        ReadOnlySpan<char> span = fileName.AsSpan();
        if (span.Contains("副本", StringComparison.OrdinalIgnoreCase)
            || span.Contains("copy", StringComparison.OrdinalIgnoreCase)
            || span.Contains(" (1)", StringComparison.Ordinal)
            || span.Contains(" (2)", StringComparison.Ordinal)
            || span.Contains("_1.", StringComparison.Ordinal))
        {
            return 1;
        }

        return 0;
    }
}
