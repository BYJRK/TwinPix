using System.Collections.Generic;

namespace TwinPix.Models;

public enum HashAlgorithmKind
{
    PHash = 0,
    DHash = 1,
    MHash = 2,
    AHash = 3,
    Exact = 4,
    DinoV2 = 5
}

public sealed record ThresholdPreset(int Percent, string Description);

public sealed record AlgorithmOption(
    HashAlgorithmKind Kind,
    string Name,
    string Description,
    int RecommendedThresholdPercent,
    bool SupportsThreshold)
{
    /// <summary>
    /// 用于参数摘要的简短名称。
    /// </summary>
    public string ShortName { get; init; } = Kind.ToString();

    public ThresholdPreset StrictPreset { get; init; } = new(97, "严格：仅匹配转码、去元数据或重命名的同源图片");

    public ThresholdPreset NormalPreset { get; init; } = new(92, "推荐：兼顾跨格式转换、缩放与压缩");

    public ThresholdPreset LoosePreset { get; init; } = new(85, "宽松：可检出调色或轻微改动的图片，建议逐组确认");

    /// <summary>
    /// 是否按画面内容查找相似照片，而非查找同一张图片的不同版本。
    /// </summary>
    public bool IsContentBased => Kind == HashAlgorithmKind.DinoV2;

    public static IReadOnlyList<AlgorithmOption> All { get; } =
    [
        new(
            HashAlgorithmKind.PHash,
            "PHash（DCT 感知哈希 · 默认）",
            "32×32 二维离散余弦变换（AVX2 加速），对缩放、有损压缩及 WebP/JXL/AVIF 跨格式转换鲁棒性最佳",
            RecommendedThresholdPercent: 92,
            SupportsThreshold: true),
        new(
            HashAlgorithmKind.DinoV2,
            "相似照片（DINOv2 内容识别）",
            "使用本地 AI 模型识别画面内容，适合从连拍或同一场景的多张照片中挑选。首次扫描较慢，图片不会上传",
            RecommendedThresholdPercent: 85,
            SupportsThreshold: true)
        {
            ShortName = "相似照片",
            StrictPreset = new(90, "严格：构图几乎相同的照片"),
            NormalPreset = new(85, "推荐：同一场景的多张照片"),
            LoosePreset = new(80, "宽松：同一场景的不同角度，建议逐组确认")
        },
        new(
            HashAlgorithmKind.DHash,
            "DHash（梯度差异哈希）",
            "9×8 横向相邻像素亮度梯度对比（SIMD 位打包），速度极快，对整体明暗变化不敏感",
            RecommendedThresholdPercent: 90,
            SupportsThreshold: true),
        new(
            HashAlgorithmKind.MHash,
            "MHash（中值感知哈希）",
            "8×8 灰度中位数二值化，对非线性伽马与对比度变化有较好抗性",
            RecommendedThresholdPercent: 94,
            SupportsThreshold: true),
        new(
            HashAlgorithmKind.AHash,
            "AHash（均值感知哈希）",
            "8×8 灰度均值对比，计算开销最低，适合高阈值快速粗筛",
            RecommendedThresholdPercent: 95,
            SupportsThreshold: true),
        new(
            HashAlgorithmKind.Exact,
            "Exact（XxHash3 字节精确匹配）",
            "基于文件大小预筛 + AVX2 XxHash3 校验，无需解码像素即可极速找出 100% 完全相同的文件副本",
            RecommendedThresholdPercent: 100,
            SupportsThreshold: false)
    ];
}
