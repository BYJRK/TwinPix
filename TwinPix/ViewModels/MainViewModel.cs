using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TwinPix.Models;
using TwinPix.Services;
using Velopack;

namespace TwinPix.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxInlineChipCandidates = 32;
    private const uint PreviewMaxSize = 2560;
    private const string DefaultEmptyStateSubtitle = "也可以直接把文件或文件夹拖进窗口";
    private const int SettingsSaveDelayMs = 400;
    private const int PreviewActionGuardMs = 400;
    private const double BaseThumbnailWidth = 210;
    private const double BaseThumbnailHeight = 120;

    private static readonly string ModelRequiredText =
        $"查找相似照片需要先下载识别模型（{ImageFormatCatalog.FormatFileSize(SimilarityModelService.SizeBytes)}），仅需一次";

    private readonly HashCacheService _hashCache = new();
    private readonly DuplicateScannerService _scanner;
    private readonly UpdateService _updateService = new();
    private readonly HashSet<string> _sourcePathSet;
    private int _folderSourceCount;
    private int _fileSourceCount;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _previewCts;
    private int _previewGuardVersion;
    private double _renderScaling = 1.0;
    private IReadOnlyList<DuplicateGroupViewModel>? _pendingRecycleScopeGroups;
    private CancellationTokenSource? _settingsSaveCts;
    private bool _isApplyingSettings;
    private bool _hasSettingsChanged;
    private UpdateInfo? _availableUpdate;
    private bool _hasAutoCheckedUpdates;

    public MainViewModel()
    {
        StringComparer pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        _scanner = new DuplicateScannerService(_hashCache);
        _sourcePathSet = new HashSet<string>(pathComparer);
        Sources = new ObservableCollection<ScanSourceItemViewModel>();
        InlineSources = new ObservableCollection<ScanSourceItemViewModel>();
        DuplicateGroups = new ObservableCollection<DuplicateGroupViewModel>();

        _isApplyingSettings = true;
        ApplySettings(SettingsService.Load());
        _isApplyingSettings = false;

        _ = RefreshHashCacheStatsAsync();
        InitializeUpdateState();
        UpdateTotals();
    }

    private void ApplySettings(AppSettings settings)
    {
        SelectedAlgorithm = AlgorithmOption.All.FirstOrDefault(a =>
                string.Equals(a.Kind.ToString(), settings.Scan.Algorithm, StringComparison.OrdinalIgnoreCase))
            ?? AlgorithmOption.All[0];

        // 必须在设置算法之后赋值，切换算法会把阈值重置为该算法的推荐值
        SimilarityThreshold = SelectedAlgorithm.SupportsThreshold
            ? Math.Clamp(settings.Scan.SimilarityThreshold, 75, 100)
            : SelectedAlgorithm.RecommendedThresholdPercent;

        SelectedKeepStrategy = KeepStrategyOption.All.FirstOrDefault(k =>
                string.Equals(k.Strategy.ToString(), settings.Scan.KeepStrategy, StringComparison.OrdinalIgnoreCase))
            ?? KeepStrategyOption.All[0];

        IncludeSubdirectories = settings.Scan.IncludeSubdirectories;
        AspectRatioGuard = settings.Scan.AspectRatioGuard;
        CaptureTimeGuard = settings.Scan.CaptureTimeGuard;
        IsHashCacheEnabled = settings.Scan.CacheHashes;

        ThemeMode = Enum.TryParse(settings.Appearance.Theme, ignoreCase: true, out AppThemeMode theme) && Enum.IsDefined(theme)
            ? theme
            : AppThemeMode.System;
        ThemeService.Apply(ThemeMode);
        ThumbnailZoom = ThumbnailZoomLevels.MinBy(level => Math.Abs((long)level - settings.Appearance.ThumbnailZoom));

        AutoCheckForUpdates = settings.Update?.AutoCheck ?? true;
    }

    private AppSettings CaptureSettings() => new()
    {
        Appearance = new AppearanceSettings
        {
            Theme = ThemeMode.ToString(),
            ThumbnailZoom = ThumbnailZoom
        },
        Scan = new ScanSettings
        {
            Algorithm = SelectedAlgorithm.Kind.ToString(),
            SimilarityThreshold = SimilarityThresholdPercent,
            KeepStrategy = SelectedKeepStrategy.Strategy.ToString(),
            IncludeSubdirectories = IncludeSubdirectories,
            AspectRatioGuard = AspectRatioGuard,
            CaptureTimeGuard = CaptureTimeGuard,
            CacheHashes = IsHashCacheEnabled
        },
        Update = new UpdateSettings
        {
            AutoCheck = AutoCheckForUpdates
        }
    };

    // 延迟合并写入，避免拖动阈值滑块时频繁写文件
    private void ScheduleSettingsSave()
    {
        if (_isApplyingSettings)
        {
            return;
        }

        _settingsSaveCts?.Cancel();
        _settingsSaveCts?.Dispose();
        _settingsSaveCts = new CancellationTokenSource();
        CancellationToken ct = _settingsSaveCts.Token;
        AppSettings snapshot = CaptureSettings();
        _hasSettingsChanged = true;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SettingsSaveDelayMs, ct);
                if (!ct.IsCancellationRequested)
                {
                    SettingsService.Save(snapshot);
                }
            }
            catch (OperationCanceledException)
            {
                // 有更新的修改，交由下一次保存
            }
        });
    }

    // 关闭窗口时同步写入最新设置，避免丢失仍在延迟中的修改
    public void FlushPendingSettings()
    {
        if (!_hasSettingsChanged)
        {
            return;
        }

        _settingsSaveCts?.Cancel();
        SettingsService.Save(CaptureSettings());
    }

    partial void OnSimilarityThresholdChanged(double value) => ScheduleSettingsSave();

    partial void OnIncludeSubdirectoriesChanged(bool value) => ScheduleSettingsSave();

    partial void OnAspectRatioGuardChanged(bool value) => ScheduleSettingsSave();

    partial void OnCaptureTimeGuardChanged(bool value) => ScheduleSettingsSave();

    partial void OnIsHashCacheEnabledChanged(bool value) => ScheduleSettingsSave();

    partial void OnThemeModeChanged(AppThemeMode value) => ScheduleSettingsSave();

    partial void OnAutoCheckForUpdatesChanged(bool value) => ScheduleSettingsSave();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSystemTheme))]
    [NotifyPropertyChangedFor(nameof(IsLightTheme))]
    [NotifyPropertyChangedFor(nameof(IsDarkTheme))]
    [NotifyPropertyChangedFor(nameof(ThemeToolTip))]
    public partial AppThemeMode ThemeMode { get; set; }

    public bool IsSystemTheme => ThemeMode == AppThemeMode.System;

    public bool IsLightTheme => ThemeMode == AppThemeMode.Light;

    public bool IsDarkTheme => ThemeMode == AppThemeMode.Dark;

    public string ThemeToolTip => ThemeMode switch
    {
        AppThemeMode.Light => "主题：浅色",
        AppThemeMode.Dark => "主题：深色",
        _ => "主题：跟随系统"
    };

    [RelayCommand]
    private void CycleTheme()
    {
        ThemeMode = ThemeMode switch
        {
            AppThemeMode.System => AppThemeMode.Light,
            AppThemeMode.Light => AppThemeMode.Dark,
            _ => AppThemeMode.System
        };

        ThemeService.Apply(ThemeMode);
    }

    public ThumbnailLoaderService ThumbnailLoader { get; } = new();

    public IReadOnlyList<int> ThumbnailZoomLevels { get; } = [50, 75, 90, 100, 110, 125, 150, 175, 200, 250];

    /// <summary>
    /// 结果列表缩略图的缩放百分比，取值始终为 <see cref="ThumbnailZoomLevels"/> 之一。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThumbnailWidth))]
    [NotifyPropertyChangedFor(nameof(ThumbnailHeight))]
    [NotifyPropertyChangedFor(nameof(CardWidth))]
    [NotifyPropertyChangedFor(nameof(ShowCardSpec))]
    [NotifyCanExecuteChangedFor(nameof(StepThumbnailZoomCommand))]
    public partial int ThumbnailZoom { get; set; } = 100;

    public double ThumbnailWidth => Math.Round(BaseThumbnailWidth * ThumbnailZoom / 100);

    public double ThumbnailHeight => Math.Round(BaseThumbnailHeight * ThumbnailZoom / 100);

    public double CardWidth => ThumbnailWidth + 18;

    // 最小一档放不下规格文字，可在详细信息中查看
    public bool ShowCardSpec => ThumbnailZoom >= 75;

    partial void OnThumbnailZoomChanged(int value)
    {
        UpdateThumbnailDecodeSize();
        ScheduleSettingsSave();
    }

    private int GetThumbnailZoomIndex(string? step)
        => ThumbnailZoomLevels.TakeWhile(level => level != ThumbnailZoom).Count()
            + (int.TryParse(step, out int delta) ? delta : 0);

    private bool CanStepThumbnailZoom(string? step)
        => GetThumbnailZoomIndex(step) is >= 0 and var index && index < ThumbnailZoomLevels.Count;

    [RelayCommand(CanExecute = nameof(CanStepThumbnailZoom))]
    private void StepThumbnailZoom(string? step)
        => ThumbnailZoom = ThumbnailZoomLevels[Math.Clamp(GetThumbnailZoomIndex(step), 0, ThumbnailZoomLevels.Count - 1)];

    public void SetRenderScaling(double scaling)
    {
        _renderScaling = scaling;
        UpdateThumbnailDecodeSize();
    }

    private void UpdateThumbnailDecodeSize()
    {
        if (!ThumbnailLoader.SetThumbnailDisplaySize(ThumbnailWidth * _renderScaling))
        {
            return;
        }

        foreach (DuplicateItemViewModel item in DuplicateGroups.SelectMany(g => g.Items))
        {
            item.RefreshThumbnail(ThumbnailLoader);
        }
    }

    public ObservableCollection<ScanSourceItemViewModel> Sources { get; }

    public ObservableCollection<ScanSourceItemViewModel> InlineSources { get; }

    public ObservableCollection<DuplicateGroupViewModel> DuplicateGroups { get; }

    public IReadOnlyList<AlgorithmOption> Algorithms => AlgorithmOption.All;

    public IReadOnlyList<KeepStrategyOption> KeepStrategies => KeepStrategyOption.All;

    [ObservableProperty]
    public partial bool IsSettingsExpanded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsThresholdEnabled))]
    [NotifyPropertyChangedFor(nameof(ThresholdDisplayText))]
    [NotifyPropertyChangedFor(nameof(ThresholdCompactBadgeText))]
    [NotifyPropertyChangedFor(nameof(CompactSettingsSummaryText))]
    [NotifyPropertyChangedFor(nameof(AlgorithmHintText))]
    [NotifyPropertyChangedFor(nameof(IsStrictPreset))]
    [NotifyPropertyChangedFor(nameof(IsNormalPreset))]
    [NotifyPropertyChangedFor(nameof(IsLoosePreset))]
    [NotifyPropertyChangedFor(nameof(NeedsSimilarityModel))]
    [NotifyCanExecuteChangedFor(nameof(RunScanCommand))]
    public partial AlgorithmOption SelectedAlgorithm { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SimilarityThresholdPercent))]
    [NotifyPropertyChangedFor(nameof(ThresholdDisplayText))]
    [NotifyPropertyChangedFor(nameof(ThresholdCompactBadgeText))]
    [NotifyPropertyChangedFor(nameof(CompactSettingsSummaryText))]
    [NotifyPropertyChangedFor(nameof(IsStrictPreset))]
    [NotifyPropertyChangedFor(nameof(IsNormalPreset))]
    [NotifyPropertyChangedFor(nameof(IsLoosePreset))]
    public partial double SimilarityThreshold { get; set; }

    [ObservableProperty]
    public partial bool IncludeSubdirectories { get; set; } = true;

    [ObservableProperty]
    public partial bool AspectRatioGuard { get; set; } = true;

    [ObservableProperty]
    public partial bool CaptureTimeGuard { get; set; } = true;

    [ObservableProperty]
    public partial bool IsHashCacheEnabled { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HashCacheSummaryText))]
    [NotifyCanExecuteChangedFor(nameof(ClearHashCacheCommand))]
    public partial HashCacheStats HashCacheStats { get; set; }

    public string HashCacheSummaryText
        => $"{HashCacheStats.ImageCount:N0} 张 · {ImageFormatCatalog.FormatFileSize(HashCacheStats.SizeBytes)}";

    [ObservableProperty]
    public partial KeepStrategyOption SelectedKeepStrategy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(CanActOnPreviewGroup))]
    [NotifyPropertyChangedFor(nameof(IsThresholdEnabled))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyCanExecuteChangedFor(nameof(RunScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearHashCacheCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearSourcesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetWorkspaceCommand))]
    [NotifyCanExecuteChangedFor(nameof(RequestRecycleCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReapplyRecommendationCommand))]
    [NotifyCanExecuteChangedFor(nameof(KeepAllImagesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateAndRestartCommand))]
    public partial bool IsScanning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyPropertyChangedFor(nameof(CanActOnPreviewGroup))]
    [NotifyCanExecuteChangedFor(nameof(RunScanCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearHashCacheCommand))]
    [NotifyCanExecuteChangedFor(nameof(ClearSourcesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetWorkspaceCommand))]
    [NotifyCanExecuteChangedFor(nameof(RequestRecycleCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmRecycleCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReapplyRecommendationCommand))]
    [NotifyCanExecuteChangedFor(nameof(KeepAllImagesCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateAndRestartCommand))]
    public partial bool IsRecycling { get; set; }

    [ObservableProperty]
    public partial double ScanProgressPercent { get; set; }

    [ObservableProperty]
    public partial bool IsProgressIndeterminate { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "就绪 · 支持 WebP、JXL、AVIF、HEIC、PNG、JPG、PSD、RAW 等格式";

    [ObservableProperty]
    public partial string EmptyStateTitle { get; set; } = "导入图片或文件夹以开始查重";

    [ObservableProperty]
    public partial string EmptyStateSubtitle { get; set; } = DefaultEmptyStateSubtitle;

    // 全屏对比预览状态
    [ObservableProperty]
    public partial bool IsPreviewOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComparisonPair))]
    [NotifyPropertyChangedFor(nameof(CanShiftPreview))]
    [NotifyPropertyChangedFor(nameof(PreviewSimilarityText))]
    [NotifyPropertyChangedFor(nameof(PreviewGroupPositionText))]
    [NotifyCanExecuteChangedFor(nameof(ShiftPreviewGroupCommand))]
    public partial DuplicateItemViewModel? PreviewLeftItem { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComparisonPair))]
    [NotifyPropertyChangedFor(nameof(PreviewSimilarityText))]
    public partial DuplicateItemViewModel? PreviewRightItem { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanActOnPreviewGroup))]
    public partial bool IsPreviewActionReady { get; set; } = true;

    [ObservableProperty]
    public partial WriteableBitmap? PreviewLeftBitmap { get; set; }

    [ObservableProperty]
    public partial WriteableBitmap? PreviewRightBitmap { get; set; }

    [ObservableProperty]
    public partial bool IsPreviewLoading { get; set; }

    // 移入回收站确认弹窗状态
    [ObservableProperty]
    public partial bool IsConfirmRecycleOpen { get; set; }

    [ObservableProperty]
    public partial string ConfirmRecycleSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConfirmRecycleWarning { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasConfirmRecycleWarning { get; set; }

    // 汇总统计属性
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResults))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    public partial int TotalGroupsCount { get; set; }

    [ObservableProperty]
    public partial int TotalKeepCount { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RequestRecycleCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmRecycleCommand))]
    public partial int TotalRecycleCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyZeroKeepWarning))]
    public partial int ZeroKeepWarningGroupCount { get; set; }

    [ObservableProperty]
    public partial string FooterSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RecycleButtonText { get; set; } = "移至回收站";

    public bool IsIdle => !IsScanning && !IsRecycling;

    public bool HasSources => Sources.Count > 0;

    public bool HasResults => TotalGroupsCount > 0;

    public bool HasWorkspaceContent => HasSources || HasResults;

    public bool ShowEmptyState => !IsScanning && TotalGroupsCount == 0;

    public bool HasComparisonPair => PreviewLeftItem is not null && PreviewRightItem is not null;

    public bool CanShiftPreview => PreviewLeftItem is { ParentGroup.Items.Count: > 2 };

    public bool CanActOnPreviewGroup => IsIdle && IsPreviewActionReady;

    private int PreviewGroupIndex => PreviewLeftItem is { } left ? DuplicateGroups.IndexOf(left.ParentGroup) : -1;

    public string PreviewGroupPositionText => $"{PreviewGroupIndex + 1:N0} / {DuplicateGroups.Count:N0}";

    partial void OnPreviewLeftItemChanged(DuplicateItemViewModel? oldValue, DuplicateItemViewModel? newValue)
    {
        oldValue?.IsPreviewLeft = false;
        newValue?.IsPreviewLeft = true;
    }

    partial void OnPreviewRightItemChanged(DuplicateItemViewModel? oldValue, DuplicateItemViewModel? newValue)
    {
        oldValue?.IsPreviewRight = false;
        newValue?.IsPreviewRight = true;
    }

    // 列表中的相似度均相对于基准图；对比界面的两张图可能都不是基准图，因此按当前这一对重新计算
    public string PreviewSimilarityText
    {
        get
        {
            if (PreviewLeftItem is not { } left || PreviewRightItem is not { } right)
            {
                return string.Empty;
            }

            return $"相似度 {SimilarityGrouper.GetSimilarityPercent(left.Record, right.Record):F1}%";
        }
    }

    public bool IsStrictPreset => IsPresetSelected(SelectedAlgorithm.StrictPreset);

    public bool IsNormalPreset => IsPresetSelected(SelectedAlgorithm.NormalPreset);

    public bool IsLoosePreset => IsPresetSelected(SelectedAlgorithm.LoosePreset);

    private bool IsPresetSelected(ThresholdPreset preset)
        => SelectedAlgorithm.SupportsThreshold && SimilarityThresholdPercent == preset.Percent;

    public bool HasAnyZeroKeepWarning => ZeroKeepWarningGroupCount > 0;

    public int SimilarityThresholdPercent => (int)Math.Round(SimilarityThreshold);

    public bool IsThresholdEnabled => IsIdle && SelectedAlgorithm.SupportsThreshold;

    public string AlgorithmHintText => SelectedAlgorithm.Description;

    public string ThresholdDisplayText
    {
        get
        {
            if (!SelectedAlgorithm.SupportsThreshold)
            {
                return "100%（字节完全一致）";
            }

            int pct = SimilarityThresholdPercent;
            if (SelectedAlgorithm.IsContentBased)
            {
                return $"画面内容相似度不低于 {pct}%";
            }

            int maxBits = SimdImageHasher.ThresholdPercentToMaxDistance(pct);
            return $"{pct}%（允许 ≤ {maxBits}/64 bit 差异）";
        }
    }

    public string ThresholdCompactBadgeText
    {
        get
        {
            if (!SelectedAlgorithm.SupportsThreshold)
            {
                return "100% · 精确";
            }

            int pct = SimilarityThresholdPercent;
            if (SelectedAlgorithm.IsContentBased)
            {
                return $"{pct}%";
            }

            int maxBits = SimdImageHasher.ThresholdPercentToMaxDistance(pct);
            return $"{pct}% · ≤{maxBits} bit";
        }
    }

    public string CompactSettingsSummaryText => SelectedAlgorithm.SupportsThreshold
        ? $"{SelectedAlgorithm.ShortName} · {SimilarityThresholdPercent}%"
        : "Exact · 100%";

    public string SourcesSummaryText
    {
        get
        {
            if (Sources.Count == 0)
            {
                return "尚未导入扫描源（支持直接拖放文件或文件夹到窗口）";
            }

            return (_folderSourceCount, _fileSourceCount) switch
            {
                (> 0, > 0) => $"已导入 {_folderSourceCount:N0} 个文件夹、{_fileSourceCount:N0} 张图片",
                (> 0, 0) => $"已导入 {_folderSourceCount:N0} 个文件夹",
                _ => $"已导入 {_fileSourceCount:N0} 张图片"
            };
        }
    }

    public bool ForceSourcesOverview => Sources.Count > MaxInlineChipCandidates;

    public string SourcesOverviewBadgeText => (_folderSourceCount, _fileSourceCount) switch
    {
        (> 0, > 0) => $"共 {Sources.Count:N0} 项：{_folderSourceCount:N0} 个文件夹 · {_fileSourceCount:N0} 张图片",
        (> 0, 0) => $"已导入 {_folderSourceCount:N0} 个文件夹",
        (> 0 or 0, > 0) => $"已导入 {_fileSourceCount:N0} 张图片",
        _ => string.Empty
    };

    public string SourcesOverviewToolTip
    {
        get
        {
            if (Sources.Count == 0)
            {
                return string.Empty;
            }

            const int MaxPreviewLines = 8;
            IEnumerable<string> previewLines = Sources
                .Take(MaxPreviewLines)
                .Select(s => $"[{s.TypeBadge}] {s.FullPath}");

            string moreSuffix = Sources.Count > MaxPreviewLines
                ? $"\n…等共 {Sources.Count:N0} 项"
                : string.Empty;

            return $"{SourcesSummaryText}\n{string.Join('\n', previewLines)}{moreSuffix}";
        }
    }

    partial void OnSelectedAlgorithmChanged(AlgorithmOption value)
    {
        SimilarityThreshold = value.RecommendedThresholdPercent;
        ScheduleSettingsSave();
    }

    partial void OnSelectedKeepStrategyChanged(KeepStrategyOption value)
    {
        if (DuplicateGroups.Count > 0)
        {
            ApplyRecommendationToAllGroups(value.Strategy, includeContentBased: false);
        }

        ScheduleSettingsSave();
    }

    public int AddPaths(IEnumerable<string> rawPaths)
    {
        int added = 0;
        foreach (string raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string fullPath;
            try
            {
                fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            }
            catch
            {
                continue;
            }

            if (Directory.Exists(fullPath))
            {
                if (_sourcePathSet.Add(fullPath))
                {
                    var vmItem = new ScanSourceItemViewModel(fullPath, isDirectory: true, RemoveSource);
                    Sources.Add(vmItem);
                    if (InlineSources.Count < MaxInlineChipCandidates)
                    {
                        InlineSources.Add(vmItem);
                    }

                    _folderSourceCount++;
                    added++;
                }
            }
            else if (File.Exists(fullPath) && ImageFormatCatalog.IsSupportedImageFile(fullPath))
            {
                if (_sourcePathSet.Add(fullPath))
                {
                    var vmItem = new ScanSourceItemViewModel(fullPath, isDirectory: false, RemoveSource);
                    Sources.Add(vmItem);
                    if (InlineSources.Count < MaxInlineChipCandidates)
                    {
                        InlineSources.Add(vmItem);
                    }

                    _fileSourceCount++;
                    added++;
                }
            }
        }

        if (added > 0)
        {
            RaiseSourcesChanged();
            StatusMessage = $"已添加 {added:N0} 个扫描项（{SourcesSummaryText}）";
        }

        return added;
    }

    [RelayCommand]
    private void RemoveSource(ScanSourceItemViewModel? item)
    {
        if (item is null || !IsIdle)
        {
            return;
        }

        if (_sourcePathSet.Remove(item.FullPath))
        {
            if (item.IsDirectory)
            {
                _folderSourceCount = Math.Max(0, _folderSourceCount - 1);
            }
            else
            {
                _fileSourceCount = Math.Max(0, _fileSourceCount - 1);
            }

            Sources.Remove(item);
            if (InlineSources.Remove(item) && Sources.Count >= MaxInlineChipCandidates)
            {
                InlineSources.Add(Sources[MaxInlineChipCandidates - 1]);
            }

            RaiseSourcesChanged();
        }
    }

    private bool CanClearSources() => IsIdle && Sources.Count > 0;

    [RelayCommand(CanExecute = nameof(CanClearSources))]
    private void ClearSources()
    {
        _sourcePathSet.Clear();
        _folderSourceCount = 0;
        _fileSourceCount = 0;
        InlineSources.Clear();
        Sources.Clear();
        RaiseSourcesChanged();
        StatusMessage = "已清空导入列表";
    }

    private bool CanResetWorkspace() => IsIdle && (Sources.Count > 0 || DuplicateGroups.Count > 0);

    [RelayCommand(CanExecute = nameof(CanResetWorkspace))]
    private void ResetWorkspace()
    {
        ClosePreview();
        _previewCts?.Dispose();
        _previewCts = null;

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;

        _pendingRecycleScopeGroups = null;
        IsConfirmRecycleOpen = false;
        ConfirmRecycleSummary = string.Empty;
        ConfirmRecycleWarning = string.Empty;
        HasConfirmRecycleWarning = false;

        _sourcePathSet.Clear();
        _folderSourceCount = 0;
        _fileSourceCount = 0;
        InlineSources.Clear();
        Sources.Clear();
        DuplicateGroups.Clear();
        ThumbnailLoader.Clear();

        IsSettingsExpanded = false;
        ScanProgressPercent = 0;
        IsProgressIndeterminate = false;

        EmptyStateTitle = "导入图片或文件夹以开始查重";
        EmptyStateSubtitle = DefaultEmptyStateSubtitle;
        StatusMessage = "就绪 · 支持 WebP、JXL、AVIF、HEIC、PNG、JPG、PSD、RAW 等格式";

        RaiseSourcesChanged();
        UpdateTotals();
    }

    [RelayCommand]
    private void SetPresetThreshold(ThresholdPreset? preset)
    {
        if (!IsThresholdEnabled || preset is null)
        {
            return;
        }

        SimilarityThreshold = preset.Percent;

        // 再次点击已选中的预设时 ToggleButton 会自行取消勾选，需强制回刷选中状态
        OnPropertyChanged(nameof(IsStrictPreset));
        OnPropertyChanged(nameof(IsNormalPreset));
        OnPropertyChanged(nameof(IsLoosePreset));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsSimilarityModel))]
    [NotifyCanExecuteChangedFor(nameof(RunScanCommand))]
    public partial bool IsSimilarityModelInstalled { get; set; } = SimilarityModelService.IsInstalled;

    [ObservableProperty]
    public partial bool IsDownloadingModel { get; set; }

    [ObservableProperty]
    public partial int ModelDownloadProgress { get; set; }

    [ObservableProperty]
    public partial string ModelStatusText { get; set; } = ModelRequiredText;

    /// <summary>
    /// 当前算法依赖的模型尚未下载，下载完成前不能开始扫描。
    /// </summary>
    public bool NeedsSimilarityModel => SelectedAlgorithm.IsContentBased && !IsSimilarityModelInstalled;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task DownloadModelAsync(CancellationToken cancellationToken)
    {
        IsDownloadingModel = true;
        ModelDownloadProgress = 0;
        ModelStatusText = "正在下载识别模型…";

        var progress = new Progress<int>(percent =>
        {
            if (IsDownloadingModel)
            {
                ModelDownloadProgress = percent;
                ModelStatusText = $"正在下载识别模型… {percent}%";
            }
        });

        try
        {
            await SimilarityModelService.DownloadAsync(progress, cancellationToken);
            ModelStatusText = ModelRequiredText;
            IsSimilarityModelInstalled = true;
            if (IsIdle)
            {
                StatusMessage = "识别模型已就绪，可以开始查找相似照片";
            }
        }
        catch when (cancellationToken.IsCancellationRequested)
        {
            ModelStatusText = ModelRequiredText;
        }
        catch
        {
            ModelStatusText = "识别模型下载失败，请检查网络后重试";
        }
        finally
        {
            IsDownloadingModel = false;
        }
    }

    private bool CanRunScan() => IsIdle && Sources.Count > 0 && !NeedsSimilarityModel;

    [RelayCommand(CanExecute = nameof(CanRunScan))]
    private async Task RunScanAsync()
    {
        ClosePreview();
        IsConfirmRecycleOpen = false;
        DuplicateGroups.Clear();
        ThumbnailLoader.Clear();
        UpdateTotals();

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = new CancellationTokenSource();
        CancellationToken ct = _scanCts.Token;

        IsScanning = true;
        IsProgressIndeterminate = true;
        ScanProgressPercent = 0;
        StatusMessage = "正在准备扫描任务…";

        var scanOptions = new ScanOptions(
            Algorithm: SelectedAlgorithm.Kind,
            SimilarityThresholdPercent: SimilarityThresholdPercent,
            IncludeSubdirectories: IncludeSubdirectories,
            AspectRatioGuard: AspectRatioGuard,
            CaptureTimeGuard: CaptureTimeGuard,
            KeepStrategy: SelectedKeepStrategy.Strategy,
            UseHashCache: IsHashCacheEnabled);

        List<string> inputPaths = Sources.Select(s => s.FullPath).ToList();

        var progress = new Progress<ScanProgressReport>(report =>
        {
            if (!IsScanning)
            {
                return;
            }

            if (report.TotalFiles <= 0)
            {
                IsProgressIndeterminate = true;
                StatusMessage = report.StageText;
            }
            else
            {
                IsProgressIndeterminate = false;
                ScanProgressPercent = Math.Clamp(report.Fraction * 100.0, 0.0, 100.0);
                string failSuffix = report.SkippedOrFailedFiles > 0 ? $" · 跳过异常 {report.SkippedOrFailedFiles}" : string.Empty;
                string cacheSuffix = report.CachedFiles > 0 ? $" · 缓存命中 {report.CachedFiles:N0}" : string.Empty;
                StatusMessage = $"{report.StageText} ({report.ProcessedFiles:N0} / {report.TotalFiles:N0}{cacheSuffix}{failSuffix})";
            }
        });

        try
        {
            ScanSummaryResult summary = await _scanner.ScanAsync(inputPaths, scanOptions, progress, ct);

            foreach (DuplicateGroupResult group in summary.Groups)
            {
                DuplicateGroups.Add(new DuplicateGroupViewModel(
                    group,
                    UpdateTotals,
                    OpenComparisonPreview,
                    HandleDeleteSingleItemRequested,
                    HandleDeleteSingleGroupRequested,
                    HandleIgnoreGroupRequested));
            }

            UpdateTotals();

            string skipNote = summary.ExactSkippedDecodes > 0
                ? $"（字节预折叠省去 {summary.ExactSkippedDecodes:N0} 次重复解码）"
                : string.Empty;
            string cacheNote = summary.CachedFiles > 0
                ? $"（缓存命中 {summary.CachedFiles:N0} 张）"
                : string.Empty;

            if (DuplicateGroups.Count > 0)
            {
                StatusMessage = $"检查完成：共扫描 {summary.TotalScannedImages:N0} 张图片{skipNote}{cacheNote}，耗时 {summary.Elapsed.TotalSeconds:F2} 秒，发现 {DuplicateGroups.Count:N0} 组重复/相似图片";
            }
            else
            {
                EmptyStateTitle = summary.TotalScannedImages < 2
                    ? "候选图片不足 2 张"
                    : "未发现重复或相似的图片";
                EmptyStateSubtitle = summary.TotalScannedImages < 2
                    ? "请添加包含更多受支持格式图片的文件夹或多张图片后再试"
                    : $"已完成对 {summary.TotalScannedImages:N0} 张图片的检查（耗时 {summary.Elapsed.TotalSeconds:F2} 秒）。如需查找更宽泛的相似图，可适当调低相似度阈值。";
                StatusMessage = $"检查完成：共扫描 {summary.TotalScannedImages:N0} 张图片{cacheNote}，耗时 {summary.Elapsed.TotalSeconds:F2} 秒，未发现重复项";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "扫描已取消";
            EmptyStateTitle = "扫描已中止";
            EmptyStateSubtitle = "可调整检查参数后重新点击「开始运行」";
        }
        catch (Exception ex)
        {
            StatusMessage = $"扫描出错：{ex.Message}";
        }
        finally
        {
            IsScanning = false;
            IsProgressIndeterminate = false;
            ScanProgressPercent = 100;
            // 模型损坏时会在加载阶段被移除，需要重新提示下载
            IsSimilarityModelInstalled = SimilarityModelService.IsInstalled;
            _ = RefreshHashCacheStatsAsync();
        }
    }

    private async Task RefreshHashCacheStatsAsync()
    {
        HashCacheStats = await Task.Run(_hashCache.GetStats);
    }

    private bool CanClearHashCache() => IsIdle && HashCacheStats.SizeBytes > 0;

    [RelayCommand(CanExecute = nameof(CanClearHashCache))]
    private async Task ClearHashCacheAsync()
    {
        bool cleared = await Task.Run(_hashCache.Clear);
        StatusMessage = cleared ? "已清除哈希缓存" : "清除哈希缓存失败：缓存文件正被占用";
        await RefreshHashCacheStatsAsync();
    }

    private bool CanCancelScan() => IsScanning;

    [RelayCommand(CanExecute = nameof(CanCancelScan))]
    private void CancelScan()
    {
        _scanCts?.Cancel();
    }

    private bool CanModifyResultSelection() => IsIdle && DuplicateGroups.Count > 0;

    [RelayCommand(CanExecute = nameof(CanModifyResultSelection))]
    private void ReapplyRecommendation()
    {
        ApplyRecommendationToAllGroups(SelectedKeepStrategy.Strategy, includeContentBased: true);
        StatusMessage = $"已按「{SelectedKeepStrategy.Name}」重新勾选推荐保留图片";
    }

    [RelayCommand(CanExecute = nameof(CanModifyResultSelection))]
    private void KeepAllImages()
    {
        foreach (DuplicateGroupViewModel group in DuplicateGroups)
        {
            group.SetAllKeep(true, notifyGlobal: false);
        }

        UpdateTotals();
        StatusMessage = "已将所有重复组设为全部保留";
    }

    // 切换保留策略时，内容相似的组只更新推荐标记，不改动用户的勾选
    private void ApplyRecommendationToAllGroups(KeepSelectionStrategy strategy, bool includeContentBased)
    {
        foreach (DuplicateGroupViewModel group in DuplicateGroups)
        {
            group.ApplyKeepStrategy(strategy, updateKeep: includeContentBased || !group.IsContentBased, notifyGlobal: false);
        }

        UpdateTotals();
    }

    private void OpenComparisonPreview(DuplicateItemViewModel clickedItem)
    {
        _previewGuardVersion++;
        IsPreviewActionReady = true;
        _ = ShowComparisonPreviewAsync(clickedItem);
    }

    // 切换到指定的组，超出范围时返回列表
    private async Task ShowPreviewGroupAsync(int groupIndex)
    {
        if (groupIndex < 0
            || groupIndex >= DuplicateGroups.Count
            || DuplicateGroups[groupIndex].AnchorOrRecommendedItem is not { } item)
        {
            ClosePreview();
            return;
        }

        // 新图片显示之前禁用删除与忽略，防止连续点击误处理尚未看到的下一组
        int version = ++_previewGuardVersion;
        IsPreviewActionReady = false;
        try
        {
            await Task.WhenAll(ShowComparisonPreviewAsync(item), Task.Delay(PreviewActionGuardMs));
        }
        finally
        {
            if (version == _previewGuardVersion)
            {
                IsPreviewActionReady = true;
            }
        }
    }

    private bool CanShiftPreviewGroup(string? direction)
        => int.TryParse(direction, out int delta)
            && PreviewGroupIndex is >= 0 and var index
            && index + delta >= 0
            && index + delta < DuplicateGroups.Count;

    [RelayCommand(CanExecute = nameof(CanShiftPreviewGroup))]
    private void ShiftPreviewGroup(string? direction)
    {
        if (IsPreviewOpen && int.TryParse(direction, out int delta))
        {
            _ = ShowPreviewGroupAsync(PreviewGroupIndex + delta);
        }
    }

    private Task ShowComparisonPreviewAsync(DuplicateItemViewModel clickedItem)
    {
        DuplicateGroupViewModel group = clickedItem.ParentGroup;
        DuplicateItemViewModel? anchor = group.AnchorOrRecommendedItem;
        IsPreviewOpen = true;

        return anchor is not null && !ReferenceEquals(anchor, clickedItem)
            ? ShowPreviewPairAsync(anchor, clickedItem)
            : ShowPreviewPairAsync(clickedItem, group.Items.FirstOrDefault(i => !ReferenceEquals(i, clickedItem)));
    }

    private Task ShowPreviewPairAsync(DuplicateItemViewModel left, DuplicateItemViewModel? right)
    {
        PreviewLeftItem = left;
        PreviewRightItem = right;
        PreviewLeftBitmap = ThumbnailLoader.GetCachedPreview(left.FilePath, PreviewMaxSize) ?? left.Thumbnail;
        PreviewRightBitmap = right is null
            ? null
            : ThumbnailLoader.GetCachedPreview(right.FilePath, PreviewMaxSize) ?? right.Thumbnail;

        return LoadPreviewBitmapsAsync(left, right);
    }

    // 右图被选中保留而左图被放弃时，下一次对比改以选中的图为基准
    private DuplicateItemViewModel? PreviewReferenceItem
        => PreviewLeftItem is { IsKeep: false } && PreviewRightItem is { IsKeep: true } right ? right : PreviewLeftItem;

    [RelayCommand]
    private void ShiftPreviewComparison(string? direction)
    {
        if (!CanShiftPreview
            || PreviewRightItem is not { } right
            || PreviewReferenceItem is not { } reference
            || !int.TryParse(direction, out int delta)
            || delta == 0)
        {
            return;
        }

        ComparePreviewItem(FindPreviewCandidate(right, reference, Math.Sign(delta)));
    }

    private static DuplicateItemViewModel FindPreviewCandidate(
        DuplicateItemViewModel current,
        DuplicateItemViewModel reference,
        int step)
    {
        ObservableCollection<DuplicateItemViewModel> items = current.ParentGroup.Items;
        int index = items.IndexOf(current);
        do
        {
            index = (index + step + items.Count) % items.Count;
        }
        while (ReferenceEquals(items[index], reference));

        return items[index];
    }

    /// <summary>
    /// 将指定图片显示在右侧。选择的正是左图时，原右图换到左侧。
    /// </summary>
    [RelayCommand]
    private void ComparePreviewItem(DuplicateItemViewModel? item)
    {
        if (!IsPreviewOpen || item is null || ReferenceEquals(item, PreviewRightItem))
        {
            return;
        }

        DuplicateItemViewModel? reference = ReferenceEquals(item, PreviewLeftItem) ? PreviewRightItem : PreviewReferenceItem;
        if (reference is not null)
        {
            _ = ShowPreviewPairAsync(reference, item);
        }
    }

    private async Task LoadPreviewBitmapsAsync(DuplicateItemViewModel left, DuplicateItemViewModel? right)
    {
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        CancellationToken ct = _previewCts.Token;

        IsPreviewLoading = true;

        try
        {
            await Task.WhenAll(
                LoadPreviewBitmapAsync(left, bitmap => PreviewLeftBitmap = bitmap, ct),
                right is null ? Task.CompletedTask : LoadPreviewBitmapAsync(right, bitmap => PreviewRightBitmap = bitmap, ct));

            if (!ct.IsCancellationRequested && right is not null && CanShiftPreview)
            {
                _ = PreloadPreviewAsync(FindPreviewCandidate(right, left, 1), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 切换了新的预览目标或退出预览，正常忽略
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsPreviewLoading = false;
            }
        }
    }

    private async Task LoadPreviewBitmapAsync(DuplicateItemViewModel item, Action<WriteableBitmap> apply, CancellationToken ct)
    {
        WriteableBitmap? bitmap = await ThumbnailLoader.LoadPreviewAsync(item.FilePath, PreviewMaxSize, ct);
        if (bitmap is not null && !ct.IsCancellationRequested)
        {
            apply(bitmap);
        }
    }

    private async Task PreloadPreviewAsync(DuplicateItemViewModel item, CancellationToken ct)
    {
        try
        {
            await ThumbnailLoader.LoadPreviewAsync(item.FilePath, PreviewMaxSize, ct);
        }
        catch (OperationCanceledException)
        {
            // 预加载被新的切换取代
        }
    }

    [RelayCommand]
    private void ClosePreview()
    {
        _previewCts?.Cancel();
        IsPreviewOpen = false;
        IsPreviewLoading = false;
        PreviewLeftItem = null;
        PreviewRightItem = null;
        PreviewLeftBitmap = null;
        PreviewRightBitmap = null;
        ThumbnailLoader.ClearPreviews();
    }

    private bool CanRequestRecycle() => IsIdle && TotalRecycleCount > 0;

    [RelayCommand(CanExecute = nameof(CanRequestRecycle))]
    private void RequestRecycle()
    {
        _pendingRecycleScopeGroups = null;
        long reclaimBytes = DuplicateGroups.Sum(g => g.ReclaimableBytes);
        ConfirmRecycleSummary = $"将 {TotalRecycleCount:N0} 张未勾选的图片移至回收站，释放 {ImageFormatCatalog.FormatFileSize(reclaimBytes)}。已勾选的 {TotalKeepCount:N0} 张会保留，可随时从回收站还原。";

        if (ZeroKeepWarningGroupCount > 0)
        {
            HasConfirmRecycleWarning = true;
            ConfirmRecycleWarning = $"有 {ZeroKeepWarningGroupCount} 组没有保留任何图片，这些组的全部副本都会被移入回收站。";
        }
        else
        {
            HasConfirmRecycleWarning = false;
            ConfirmRecycleWarning = string.Empty;
        }

        IsConfirmRecycleOpen = true;
        ConfirmRecycleCommand.NotifyCanExecuteChanged();
    }

    private async void HandleDeleteSingleItemRequested(DuplicateItemViewModel item)
    {
        if (!IsIdle)
        {
            return;
        }

        DuplicateGroupViewModel group = item.ParentGroup;
        int itemIndex = group.Items.IndexOf(item);
        if (itemIndex < 0)
        {
            return;
        }

        await ExecuteRecycleSingleItemAsync(group, item, itemIndex);
    }

    private async Task ExecuteRecycleSingleItemAsync(
        DuplicateGroupViewModel group,
        DuplicateItemViewModel item,
        int itemIndex)
    {
        IsRecycling = true;
        StatusMessage = $"正在将「{item.FileName}」移至系统回收站…";

        try
        {
            RecycleOperationResult result = await RecycleBinService.MoveToRecycleBinAsync(
                [(item.FilePath, item.Record.FileSizeBytes)]);

            if (result.SucceededPaths.Count == 0)
            {
                string error = result.FailedPaths.Count > 0 ? result.FailedPaths[0].Error : "未知错误";
                if (IsPreviewingGroup(group))
                {
                    ClosePreview();
                }

                StatusMessage = $"移入回收站失败（{item.FileName}）：{error}";
                return;
            }

            ThumbnailLoader.RemoveFromCache([item.FilePath]);

            bool isPreviewingThisGroup = IsPreviewingGroup(group);
            bool wasPreviewLeft = ReferenceEquals(PreviewLeftItem, item);
            bool wasPreviewRight = ReferenceEquals(PreviewRightItem, item);
            bool wasRecommended = item.IsRecommended;
            int groupIndex = DuplicateGroups.IndexOf(group);

            group.Items.Remove(item);

            bool groupRemoved = false;
            if (group.Items.Count < 2)
            {
                DuplicateGroups.Remove(group);
                groupRemoved = true;
            }
            else if (wasRecommended)
            {
                group.ApplyKeepStrategy(SelectedKeepStrategy.Strategy, updateKeep: false, notifyGlobal: false);
            }
            else
            {
                group.NotifyItemsMutated();
            }

            UpdateTotals();

            if (isPreviewingThisGroup)
            {
                if (groupRemoved)
                {
                    _ = ShowPreviewGroupAsync(groupIndex);
                }
                else
                {
                    UpdatePreviewAfterSingleItemRemoved(group, itemIndex, wasPreviewLeft, wasPreviewRight);
                }
            }

            if (DuplicateGroups.Count == 0)
            {
                EmptyStateTitle = "重复图片清理完成";
                EmptyStateSubtitle = $"已将重复图片移至系统回收站（本次释放 {ImageFormatCatalog.FormatFileSize(result.ReclaimedBytes)} 空间）";
            }

            StatusMessage = $"已将「{item.FileName}」移至回收站（释放 {ImageFormatCatalog.FormatFileSize(result.ReclaimedBytes)}）";
        }
        finally
        {
            IsRecycling = false;
        }
    }

    private void UpdatePreviewAfterSingleItemRemoved(
        DuplicateGroupViewModel group,
        int removedIndex,
        bool wasPreviewLeft,
        bool wasPreviewRight)
    {
        OnPropertyChanged(nameof(CanShiftPreview));

        ObservableCollection<DuplicateItemViewModel> items = group.Items;
        if (items.Count < 2)
        {
            return;
        }

        if (wasPreviewLeft)
        {
            DuplicateItemViewModel newLeft = PreviewRightItem is { } survivingRight && items.Contains(survivingRight)
                ? survivingRight
                : items[0];
            int nextIndex = (items.IndexOf(newLeft) + 1) % items.Count;
            _ = ShowPreviewPairAsync(newLeft, items[nextIndex]);
        }
        else if (wasPreviewRight && PreviewLeftItem is { } currentLeft)
        {
            int nextIndex = removedIndex % items.Count;
            if (ReferenceEquals(items[nextIndex], currentLeft))
            {
                nextIndex = (nextIndex + 1) % items.Count;
            }

            _ = ShowPreviewPairAsync(currentLeft, items[nextIndex]);
        }
    }

    private async void HandleDeleteSingleGroupRequested(DuplicateGroupViewModel group)
    {
        if (!IsIdle || group.RecycleCount <= 0)
        {
            return;
        }

        // 若该行未勾选任何保留项（整组全部会被删除），弹出安全确认框防止误删全部副本
        if (group.KeepCount == 0)
        {
            _pendingRecycleScopeGroups = [group];
            ConfirmRecycleSummary = $"将本组的 {group.RecycleCount:N0} 张图片移至回收站，释放 {ImageFormatCatalog.FormatFileSize(group.ReclaimableBytes)}。";
            HasConfirmRecycleWarning = true;
            ConfirmRecycleWarning = "本组没有保留任何图片，全部副本都会被移入回收站。";
            IsConfirmRecycleOpen = true;
            ConfirmRecycleCommand.NotifyCanExecuteChanged();
            return;
        }

        await ExecuteRecycleForGroupsAsync([group]);
    }

    private void HandleIgnoreGroupRequested(DuplicateGroupViewModel group)
    {
        if (!IsIdle)
        {
            return;
        }

        int count = group.Items.Count;
        int groupIndex = DuplicateGroups.IndexOf(group);
        bool isPreviewing = IsPreviewingGroup(group);

        if (DuplicateGroups.Remove(group))
        {
            UpdateTotals();
            if (DuplicateGroups.Count == 0)
            {
                EmptyStateTitle = "所有重复项已处理完毕";
                EmptyStateSubtitle = "您可以重新调整参数运行检查，或导入新的图片与文件夹";
            }

            StatusMessage = $"已忽略 1 组（{count} 张全部保留）";

            if (isPreviewing)
            {
                _ = ShowPreviewGroupAsync(groupIndex);
            }
        }
    }

    private bool IsPreviewingGroup(DuplicateGroupViewModel group)
        => IsPreviewOpen && ReferenceEquals(PreviewLeftItem?.ParentGroup, group);

    [RelayCommand]
    private void CancelConfirmRecycle()
    {
        if (!IsRecycling)
        {
            _pendingRecycleScopeGroups = null;
            IsConfirmRecycleOpen = false;
        }
    }

    private bool CanConfirmRecycle() => !IsRecycling && TotalRecycleCount > 0;

    [RelayCommand(CanExecute = nameof(CanConfirmRecycle))]
    private async Task ConfirmRecycleAsync()
    {
        IReadOnlyList<DuplicateGroupViewModel> targetGroups = _pendingRecycleScopeGroups ?? DuplicateGroups.ToList();
        _pendingRecycleScopeGroups = null;
        await ExecuteRecycleForGroupsAsync(targetGroups);
    }

    private async Task ExecuteRecycleForGroupsAsync(IReadOnlyList<DuplicateGroupViewModel> targetGroups)
    {
        bool isSingleGroup = targetGroups.Count == 1 && DuplicateGroups.Count > 1;
        List<(DuplicateGroupViewModel Group, DuplicateItemViewModel Item)> targets = targetGroups
            .SelectMany(g => g.Items.Where(i => !i.IsKeep).Select(i => (g, i)))
            .ToList();

        if (targets.Count == 0)
        {
            IsConfirmRecycleOpen = false;
            return;
        }

        IsRecycling = true;
        StatusMessage = $"正在将 {targets.Count:N0} 张图片移至系统回收站…";

        try
        {
            List<(string FilePath, long SizeBytes)> payload = targets
                .Select(t => (t.Item.FilePath, t.Item.Record.FileSizeBytes))
                .ToList();

            RecycleOperationResult result = await RecycleBinService.MoveToRecycleBinAsync(payload);

            StringComparer pathComparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
            var deletedSet = new HashSet<string>(result.SucceededPaths, pathComparer);

            ThumbnailLoader.RemoveFromCache(deletedSet);

            DuplicateGroupViewModel? previewedGroup = targetGroups.FirstOrDefault(IsPreviewingGroup);
            int previewedIndex = previewedGroup is null ? -1 : DuplicateGroups.IndexOf(previewedGroup);
            var targetedGroups = new HashSet<DuplicateGroupViewModel>(targets.Select(t => t.Group));

            foreach (DuplicateGroupViewModel group in targetGroups.ToList())
            {
                for (int iIdx = group.Items.Count - 1; iIdx >= 0; iIdx--)
                {
                    if (deletedSet.Contains(group.Items[iIdx].FilePath))
                    {
                        group.Items.RemoveAt(iIdx);
                    }
                }

                // 组内所有待删图片均已移入回收站，或剩余不足 2 张时，均视为该组已处理完毕
                bool resolved = group.Items.Count < 2
                    || (targetedGroups.Contains(group) && group.Items.All(i => i.IsKeep));

                if (resolved)
                {
                    DuplicateGroups.Remove(group);
                }
                else
                {
                    group.NotifyItemsMutated();
                }
            }

            UpdateTotals();
            IsConfirmRecycleOpen = false;

            if (previewedGroup is not null)
            {
                if (result.FailedPaths.Count > 0)
                {
                    // 返回列表，让底栏的失败信息可见
                    ClosePreview();
                }
                else
                {
                    int nextIndex = DuplicateGroups.Contains(previewedGroup) ? previewedIndex + 1 : previewedIndex;
                    _ = ShowPreviewGroupAsync(nextIndex);
                }
            }

            if (DuplicateGroups.Count == 0)
            {
                EmptyStateTitle = "重复图片清理完成";
                EmptyStateSubtitle = $"已将未勾选的重复图片移至系统回收站（本次释放 {ImageFormatCatalog.FormatFileSize(result.ReclaimedBytes)} 空间）";
            }

            StatusMessage = result.FailedPaths.Count == 0
                ? (isSingleGroup
                    ? $"已将本组 {result.SucceededPaths.Count:N0} 张图片移至回收站（释放 {ImageFormatCatalog.FormatFileSize(result.ReclaimedBytes)}）"
                    : $"清理完成：成功将 {result.SucceededPaths.Count:N0} 张图片移至回收站，释放 {ImageFormatCatalog.FormatFileSize(result.ReclaimedBytes)} 空间")
                : $"部分完成：已移入回收站 {result.SucceededPaths.Count:N0} 张（释放 {ImageFormatCatalog.FormatFileSize(result.ReclaimedBytes)}），{result.FailedPaths.Count} 张失败（{result.FailedPaths[0].Error}）";
        }
        finally
        {
            IsRecycling = false;
        }
    }

    private void RaiseSourcesChanged()
    {
        OnPropertyChanged(nameof(HasSources));
        OnPropertyChanged(nameof(ForceSourcesOverview));
        OnPropertyChanged(nameof(SourcesSummaryText));
        OnPropertyChanged(nameof(SourcesOverviewBadgeText));
        OnPropertyChanged(nameof(SourcesOverviewToolTip));
        OnPropertyChanged(nameof(HasWorkspaceContent));
        RunScanCommand.NotifyCanExecuteChanged();
        ClearSourcesCommand.NotifyCanExecuteChanged();
        ResetWorkspaceCommand.NotifyCanExecuteChanged();
    }

    private void UpdateTotals()
    {
        int groups = DuplicateGroups.Count;
        int keep = 0;
        int recycle = 0;
        int zeroKeepGroups = 0;
        long reclaimBytes = 0;

        foreach (DuplicateGroupViewModel g in DuplicateGroups)
        {
            int gKeep = 0;
            foreach (DuplicateItemViewModel item in g.Items)
            {
                if (item.IsKeep)
                {
                    keep++;
                    gKeep++;
                }
                else
                {
                    recycle++;
                    reclaimBytes += item.Record.FileSizeBytes;
                }
            }

            if (g.Items.Count > 0 && gKeep == 0)
            {
                zeroKeepGroups++;
            }
        }

        TotalGroupsCount = groups;
        TotalKeepCount = keep;
        TotalRecycleCount = recycle;
        ZeroKeepWarningGroupCount = zeroKeepGroups;
        OnPropertyChanged(nameof(HasWorkspaceContent));

        if (groups == 0)
        {
            FooterSummaryText = string.Empty;
            RecycleButtonText = "移至回收站";
        }
        else
        {
            string warnPart = zeroKeepGroups > 0 ? $" · ⚠ {zeroKeepGroups} 组未保留" : string.Empty;
            FooterSummaryText = $"{groups:N0} 组 · 保留 {keep:N0} 张{warnPart}";
            RecycleButtonText = recycle > 0
                ? $"移至回收站 · {recycle:N0} 张 · {ImageFormatCatalog.FormatFileSize(reclaimBytes)}"
                : "移至回收站";
        }

        ReapplyRecommendationCommand.NotifyCanExecuteChanged();
        KeepAllImagesCommand.NotifyCanExecuteChanged();
        ResetWorkspaceCommand.NotifyCanExecuteChanged();
    }

    public string CurrentVersionText => $"v{_updateService.CurrentVersion}";

    public bool IsInstalledApp => _updateService.IsInstalled;

    [ObservableProperty]
    public partial bool AutoCheckForUpdates { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdatesAction))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadUpdateCommand))]
    public partial bool IsCheckingForUpdates { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdatesAction))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateAndRestartCommand))]
    public partial bool IsDownloadingUpdate { get; set; }

    [ObservableProperty]
    public partial int DownloadUpdateProgress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateAttention))]
    [NotifyPropertyChangedFor(nameof(ShowCheckForUpdatesButton))]
    [NotifyPropertyChangedFor(nameof(UpdateToolTip))]
    [NotifyCanExecuteChangedFor(nameof(DownloadUpdateCommand))]
    public partial bool HasAvailableUpdate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateAttention))]
    [NotifyPropertyChangedFor(nameof(ShowCheckForUpdatesButton))]
    [NotifyPropertyChangedFor(nameof(UpdateToolTip))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateAndRestartCommand))]
    public partial bool IsUpdateReadyToRestart { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateToolTip))]
    public partial string? AvailableUpdateVersion { get; set; }

    [ObservableProperty]
    public partial string UpdateStatusText { get; set; } = string.Empty;

    public bool HasUpdateAttention => HasAvailableUpdate || IsUpdateReadyToRestart;

    public bool ShowCheckForUpdatesButton => IsInstalledApp && !HasAvailableUpdate && !IsUpdateReadyToRestart;

    public bool CanCheckUpdatesAction => !IsCheckingForUpdates && !IsDownloadingUpdate;

    public string UpdateToolTip => IsUpdateReadyToRestart
        ? $"v{AvailableUpdateVersion} 已就绪，点击重启更新"
        : HasAvailableUpdate
            ? $"发现新版本 v{AvailableUpdateVersion}"
            : $"更新 ({CurrentVersionText})";

    private void InitializeUpdateState()
    {
        if (!_updateService.IsInstalled)
        {
            UpdateStatusText = "便携 / 开发模式";
            return;
        }

        if (_updateService.PendingRestartAsset is { } pending)
        {
            AvailableUpdateVersion = pending.Version.ToString();
            IsUpdateReadyToRestart = true;
            UpdateStatusText = $"v{AvailableUpdateVersion} 已下载，重启后生效";
            return;
        }

        UpdateStatusText = "点击检查新版本";
    }

    public void StartAutoUpdateCheckIfEnabled()
    {
        if (_hasAutoCheckedUpdates || !AutoCheckForUpdates || !_updateService.IsInstalled || IsUpdateReadyToRestart)
        {
            return;
        }

        _hasAutoCheckedUpdates = true;
        _ = RunAutoUpdateCheckAsync();
    }

    private async Task RunAutoUpdateCheckAsync()
    {
        // 错开冷启动，避免影响首屏响应
        await Task.Delay(2500);
        await CheckForUpdatesInternalAsync(silent: true);
    }

    private bool CanCheckForUpdates() => _updateService.IsInstalled && !IsCheckingForUpdates && !IsDownloadingUpdate;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesAsync() => CheckForUpdatesInternalAsync(silent: false);

    private async Task CheckForUpdatesInternalAsync(bool silent)
    {
        if (!_updateService.IsInstalled || IsCheckingForUpdates || IsDownloadingUpdate)
        {
            return;
        }

        IsCheckingForUpdates = true;
        if (!silent)
        {
            UpdateStatusText = "正在检查更新…";
        }

        try
        {
            UpdateInfo? updateInfo = await _updateService.CheckForUpdatesAsync();
            if (updateInfo is not null)
            {
                _availableUpdate = updateInfo;
                AvailableUpdateVersion = updateInfo.TargetFullRelease.Version.ToString();
                HasAvailableUpdate = true;
                IsUpdateReadyToRestart = false;
                UpdateStatusText = $"发现新版本 v{AvailableUpdateVersion}";
            }
            else
            {
                _availableUpdate = null;
                AvailableUpdateVersion = null;
                HasAvailableUpdate = false;
                if (!IsUpdateReadyToRestart)
                {
                    UpdateStatusText = "已是最新版本";
                }
            }
        }
        catch
        {
            if (!silent)
            {
                UpdateStatusText = "检查失败，请稍后重试";
            }
        }
        finally
        {
            IsCheckingForUpdates = false;
        }
    }

    private bool CanDownloadUpdate() =>
        _updateService.IsInstalled && HasAvailableUpdate && _availableUpdate is not null && !IsCheckingForUpdates && !IsDownloadingUpdate;

    [RelayCommand(CanExecute = nameof(CanDownloadUpdate))]
    private async Task DownloadUpdateAsync()
    {
        if (_availableUpdate is not { } updateInfo || IsDownloadingUpdate)
        {
            return;
        }

        IsDownloadingUpdate = true;
        DownloadUpdateProgress = 0;
        UpdateStatusText = $"正在下载 v{AvailableUpdateVersion} (0%)";

        try
        {
            await _updateService.DownloadUpdatesAsync(updateInfo, progress =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    DownloadUpdateProgress = progress;
                    UpdateStatusText = $"正在下载 v{AvailableUpdateVersion} ({progress}%)";
                });
            });

            HasAvailableUpdate = false;
            IsUpdateReadyToRestart = true;
            DownloadUpdateProgress = 100;
            UpdateStatusText = $"v{AvailableUpdateVersion} 已就绪";
        }
        catch
        {
            UpdateStatusText = "下载失败，请稍后重试";
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    private bool CanApplyUpdateAndRestart() => _updateService.IsInstalled && IsUpdateReadyToRestart && !IsDownloadingUpdate && IsIdle;

    [RelayCommand(CanExecute = nameof(CanApplyUpdateAndRestart))]
    private void ApplyUpdateAndRestart()
    {
        FlushPendingSettings();
        _updateService.ApplyUpdatesAndRestart(_availableUpdate);
    }

    [RelayCommand]
    private void OpenReleasesPage() => UpdateService.OpenReleasesPage();
}

