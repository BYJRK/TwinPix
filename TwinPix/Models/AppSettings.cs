namespace TwinPix.Models;

// 枚举类设置以名称字符串保存，便于手动编辑；读取时按名称解析，无效值回退为默认值
public sealed class AppSettings
{
    public AppearanceSettings Appearance { get; set; } = new();

    public ScanSettings Scan { get; set; } = new();

    public UpdateSettings Update { get; set; } = new();
}

public sealed class AppearanceSettings
{
    public string Theme { get; set; } = nameof(AppThemeMode.System);

    public int ThumbnailZoom { get; set; } = 100;
}

public sealed class UpdateSettings
{
    public bool AutoCheck { get; set; } = true;
}

public sealed class ScanSettings
{
    public string Algorithm { get; set; } = nameof(HashAlgorithmKind.PHash);

    public int SimilarityThreshold { get; set; } = 92;

    public string KeepStrategy { get; set; } = nameof(KeepSelectionStrategy.HighestResolutionThenLargerSize);

    public bool IncludeSubdirectories { get; set; } = true;

    public bool AspectRatioGuard { get; set; } = true;

    public bool CaptureTimeGuard { get; set; } = true;

    public bool CacheHashes { get; set; } = true;
}
