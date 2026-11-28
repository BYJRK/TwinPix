using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TwinPix.Models;
using TwinPix.Services;

namespace TwinPix.ViewModels;

public sealed partial class DuplicateItemViewModel : ObservableObject
{
    private readonly Action<DuplicateItemViewModel> _onKeepChanged;
    private readonly Action<DuplicateItemViewModel> _onInspectRequested;
    private int _thumbnailLoadRequested;
    private bool _suppressKeepNotification;

    public DuplicateItemViewModel(
        DuplicateMatchItem match,
        DuplicateGroupViewModel parentGroup,
        Action<DuplicateItemViewModel> onKeepChanged,
        Action<DuplicateItemViewModel> onInspectRequested)
    {
        Record = match.Image;
        ParentGroup = parentGroup;
        IsAnchor = match.IsAnchor;
        HammingDistance = match.HammingDistance;
        SimilarityPercent = match.SimilarityPercent;
        _onKeepChanged = onKeepChanged;
        _onInspectRequested = onInspectRequested;

        _suppressKeepNotification = true;
        IsRecommended = match.RecommendedKeep;
        IsKeep = match.RecommendedKeep;
        _suppressKeepNotification = false;
    }

    public ScannedImageRecord Record { get; }

    public DuplicateGroupViewModel ParentGroup { get; }

    public bool IsAnchor { get; }

    public int HammingDistance { get; }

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

    public string CardToolTipText =>
        $"{Record.FileName}\n路径：{Record.FilePath}\n分辨率：{DimensionsText} ({MegapixelsText})\n大小：{FileSizeText}\n修改时间：{ModifiedTimeText}\n状态：{SimilarityBadgeText}";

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

    public async Task EnsureThumbnailLoadedAsync(ThumbnailLoaderService loader, CancellationToken cancellationToken = default)
    {
        if (Thumbnail is not null)
        {
            return;
        }

        if (loader.TryGetCachedThumbnail(Record.FilePath, out WriteableBitmap? cached) && cached is not null)
        {
            Thumbnail = cached;
            return;
        }

        if (Interlocked.Exchange(ref _thumbnailLoadRequested, 1) == 1)
        {
            return;
        }

        IsThumbnailLoading = true;
        try
        {
            WriteableBitmap? bmp = await loader.LoadThumbnailAsync(Record.FilePath, cancellationToken);
            if (bmp is not null)
            {
                await Dispatcher.UIThread.InvokeAsync(() => Thumbnail = bmp);
            }
        }
        catch
        {
            Interlocked.Exchange(ref _thumbnailLoadRequested, 0);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => IsThumbnailLoading = false);
        }
    }

    [RelayCommand]
    private void InspectPreview() => _onInspectRequested(this);

    [RelayCommand]
    private void RevealInExplorer() => RecycleBinService.RevealInFileExplorer(Record.FilePath);

    [RelayCommand]
    private void OpenExternal() => RecycleBinService.OpenWithDefaultApp(Record.FilePath);
}
