using System.Collections.Generic;

namespace TwinPix.Models;

public enum KeepSelectionStrategy
{
    HighestResolutionThenLargerSize = 0,
    HighestResolutionThenSmallerSize = 1,
    SmallestFileSize = 2,
    OldestModifiedTime = 3
}

public sealed record KeepStrategyOption(
    KeepSelectionStrategy Strategy,
    string Name,
    string Description)
{
    public static IReadOnlyList<KeepStrategyOption> All { get; } =
    [
        new(
            KeepSelectionStrategy.HighestResolutionThenLargerSize,
            "分辨率最高优先（同分辨率留大体积）",
            "优先保留像素尺寸最大的图片；若分辨率相同，优先保留细节更丰富的较大文件"),
        new(
            KeepSelectionStrategy.HighestResolutionThenSmallerSize,
            "分辨率最高优先（同分辨率留小体积）",
            "优先保留像素尺寸最大的图片；若分辨率相同，优先保留如 JXL/AVIF/WebP 等更省空间的文件"),
        new(
            KeepSelectionStrategy.SmallestFileSize,
            "文件体积最小优先（最省空间）",
            "每组中默认勾选保留占用磁盘空间最小的一张"),
        new(
            KeepSelectionStrategy.OldestModifiedTime,
            "修改时间最早优先（保留最早原图）",
            "优先保留修改时间最早的原始文件，清理后续复制或导出的副本")
    ];
}
