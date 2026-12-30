using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TwinPix.Models;
using TwinPix.Services;

namespace TwinPix.ViewModels;

public sealed partial class DuplicateItemViewModel : ObservableObject
{
    private readonly Action<DuplicateItemViewModel> _onKeepChanged;
    private readonly Action<DuplicateItemViewModel> _onInspectRequested;
    private readonly Action<DuplicateItemViewModel> _onDeleteRequested;
    private int _thumbnailUsers;
    private uint _requestedThumbnailSize;
    private CancellationTokenSource? _thumbnailCts;
    private bool _suppressKeepNotification;

    public DuplicateItemViewModel(
        DuplicateMatchItem match,
        DuplicateGroupViewModel parentGroup,
        Action<DuplicateItemViewModel> onKeepChanged,
        Action<DuplicateItemViewModel> onInspectRequested,
        Action<DuplicateItemViewModel> onDeleteRequested)
    {
        Record = match.Image;
        ParentGroup = parentGroup;
        IsAnchor = match.IsAnchor;
        SimilarityPercent = match.SimilarityPercent;
        _onKeepChanged = onKeepChanged;
        _onInspectRequested = onInspectRequested;
        _onDeleteRequested = onDeleteRequested;

        _suppressKeepNotification = true;
        IsRecommended = match.RecommendedKeep;
        IsKeep = match.RecommendedKeep || parentGroup.IsContentBased;
        _suppressKeepNotification = false;
    }

    public ScannedImageRecord Record { get; }

    public DuplicateGroupViewModel ParentGroup { get; }

    public bool IsAnchor { get; }

    public double SimilarityPercent { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeepStatusText))]
    [NotifyPropertyChangedFor(nameof(IsMarkedForRecycle))]
    public partial bool IsKeep { get; set; }

    [ObservableProperty]
    public partial bool IsRecommended { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    public partial WriteableBitmap? Thumbnail { get; set; }

    [ObservableProperty]
    public partial bool IsThumbnailLoading { get; set; }

    // 在全屏对比中的当前位置，用于缩略图条高亮
    [ObservableProperty]
    public partial bool IsPreviewLeft { get; set; }

    [ObservableProperty]
    public partial bool IsPreviewRight { get; set; }

    public bool HasThumbnail => Thumbnail is not null;

    public bool IsMarkedForRecycle => !IsKeep;

    public string FileName => Record.FileName;

    public string FilePath => Record.FilePath;

    public string DirectoryPath => Record.DirectoryPath;

    public string FormatBadge => Record.FormatName;

    public string DimensionsText => $"{Record.Width} × {Record.Height}";

    public string MegapixelsText => $"{Record.PixelCount / 1_000_000.0:F2} MP";

    public string FileSizeText => ImageFormatCatalog.FormatFileSize(Record.FileSizeBytes);

    public string ModifiedTimeText => Record.LastWriteTimeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public string SimilarityBadgeText => IsAnchor ? "基准原图" : $"相似度 {SimilarityPercent:F1}%";

    public string KeepStatusText => IsKeep ? "保留" : "待删";

    public string CompactSpecText => $"{Record.Width}×{Record.Height} · {FileSizeText}";

    public string ResolutionDetailText => $"{DimensionsText}（{MegapixelsText}）";

    partial void OnIsKeepChanged(bool value)
    {
        if (!_suppressKeepNotification)
        {
            _onKeepChanged(this);
        }
    }

    internal void SetKeepSilently(bool keep, bool recommended)
    {
        _suppressKeepNotification = true;
        try
        {
            IsRecommended = recommended;
            IsKeep = keep;
        }
        finally
        {
            _suppressKeepNotification = false;
        }
    }

    /// <summary>
    /// 有控件开始显示缩略图时调用，须与 <see cref="ReleaseThumbnail"/> 成对出现。
    /// </summary>
    public void AcquireThumbnail(ThumbnailLoaderService loader)
    {
        _thumbnailUsers++;
        RefreshThumbnail(loader);
    }

    /// <summary>
    /// 不再有控件显示时释放位图，由加载服务的有界缓存决定是否保留，避免浏览大量结果后内存持续增长。
    /// </summary>
    public void ReleaseThumbnail()
    {
        if (--_thumbnailUsers > 0)
        {
            return;
        }

        _thumbnailCts?.Cancel();
        _thumbnailCts = null;
        _requestedThumbnailSize = 0;
        Thumbnail = null;
        IsThumbnailLoading = false;
    }

    /// <summary>
    /// 正在显示且清晰度不足时重新加载，加载期间继续显示原有位图。
    /// </summary>
    public void RefreshThumbnail(ThumbnailLoaderService loader)
    {
        if (_thumbnailUsers > 0 && _requestedThumbnailSize < loader.ThumbnailDecodeSize)
        {
            _ = LoadThumbnailAsync(loader, loader.ThumbnailDecodeSize);
        }
    }

    private async Task LoadThumbnailAsync(ThumbnailLoaderService loader, uint size)
    {
        _thumbnailCts?.Cancel();
        _thumbnailCts = null;
        _requestedThumbnailSize = size;

        if (loader.GetCachedThumbnail(FilePath, size) is { } cached)
        {
            Thumbnail = cached;
            IsThumbnailLoading = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _thumbnailCts = cts;
        IsThumbnailLoading = Thumbnail is null;

        try
        {
            WriteableBitmap? bitmap = await loader.LoadThumbnailAsync(FilePath, size, cts.Token);
            if (bitmap is not null && !cts.IsCancellationRequested)
            {
                Thumbnail = bitmap;
            }
        }
        catch (OperationCanceledException)
        {
            // 已滚动离开或改用更高清晰度
        }
        finally
        {
            if (ReferenceEquals(_thumbnailCts, cts))
            {
                _thumbnailCts = null;
                IsThumbnailLoading = false;
            }
        }
    }

    [RelayCommand]
    private void KeepOnly() => ParentGroup.KeepOnly(this);

    [RelayCommand]
    private void InspectPreview() => _onInspectRequested(this);

    [RelayCommand]
    private void DeleteItem() => _onDeleteRequested(this);

    [RelayCommand]
    private void RevealInExplorer() => RecycleBinService.RevealInFileExplorer(Record.FilePath);

    [RelayCommand]
    private void OpenExternal() => RecycleBinService.OpenWithDefaultApp(Record.FilePath);
}
