using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TwinPix.Services;
using TwinPix.ViewModels;

namespace TwinPix.Views;

public partial class MainWindow : Window
{
    private const double MaxZoom = 20;
    private const double ZoomStep = 1.2;

    private static readonly FilePickerFileType SupportedImagesFileType = new("受支持的图片格式 (WebP, JXL, AVIF, PNG, JPG...)")
    {
        Patterns = ImageFormatCatalog.FilePickerPatterns.ToArray()
    };

    private readonly Dictionary<Control, DuplicateItemViewModel> _thumbnailHosts = [];
    private readonly TaskbarProgressService _taskbarProgress = new();

    private MainViewModel? _observedViewModel;
    private DuplicateGroupViewModel? _previewedGroup;
    private DuplicateGroupViewModel? _scrollAnchorGroup;
    private double _pendingZoomDelta;
    private bool _allowClose;
    private bool _isExitConfirmOpen;

    private double _zoom = 1;
    private Vector _panOffset;
    private Point? _panStartPoint;
    private Vector _panStartOffset;

    public MainWindow()
    {
        InitializeComponent();

        AddHandler(DragDrop.DragEnterEvent, OnWindowDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnWindowDragLeave);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);
        AddHandler(KeyDownEvent, OnWindowPreviewKeyDown, RoutingStrategies.Tunnel);
        ResultsList.AddHandler(PointerWheelChangedEvent, OnResultsPointerWheelChanged, RoutingStrategies.Tunnel);
        ScalingChanged += (_, _) => _observedViewModel?.SetRenderScaling(RenderScaling);

        foreach (Border host in new[] { FullLeftHost, FullRightHost })
        {
            host.PointerWheelChanged += OnFullPreviewPointerWheelChanged;
            host.PointerPressed += OnFullPreviewPointerPressed;
            host.PointerMoved += OnFullPreviewPointerMoved;
            host.PointerReleased += OnFullPreviewPointerReleased;
            host.PointerCaptureLost += (_, _) => _panStartPoint = null;
            host.DoubleTapped += (_, _) => ResetZoom();
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_observedViewModel is not null)
        {
            _observedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _observedViewModel = DataContext as MainViewModel;
        if (_observedViewModel is not null)
        {
            _observedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _observedViewModel.SetRenderScaling(RenderScaling);
        }

        UpdateTaskbarProgress();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        UpdateTaskbarProgress();
        _observedViewModel?.StartAutoUpdateCheckIfEnabled();
    }

    protected override void OnClosed(EventArgs e)
    {
        _taskbarProgress.Dispose();
        base.OnClosed(e);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_allowClose
            && e.CloseReason != WindowCloseReason.OSShutdown
            && _observedViewModel is { HasResults: true } vm)
        {
            e.Cancel = true;

            if (!_isExitConfirmOpen)
            {
                _isExitConfirmOpen = true;
                _ = ConfirmExitAsync(vm.TotalGroupsCount);
            }

            return;
        }

        _observedViewModel?.FlushPendingSettings();
        base.OnClosing(e);
    }

    private async Task ConfirmExitAsync(int unresolvedGroupCount)
    {
        try
        {
            var dialog = new ExitConfirmDialog(unresolvedGroupCount);
            bool shouldExit = await dialog.ShowDialog<bool>(this);
            if (shouldExit)
            {
                _allowClose = true;
                Close();
            }
        }
        finally
        {
            _isExitConfirmOpen = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsPreviewOpen):
                ResetZoom();
                if (_observedViewModel is { IsPreviewOpen: false } && _previewedGroup is { } group)
                {
                    // 全屏中可能已切换到其他组，返回列表时定位到最后查看的组
                    if (ResultsList.Items.Contains(group))
                    {
                        ResultsList.ScrollIntoView(group);
                    }

                    _previewedGroup = null;
                }

                break;

            case nameof(MainViewModel.ThumbnailZoom):
                KeepResultsScrollAnchor();
                break;

            // 同组内切换图片时保留缩放与位置，便于逐张比较同一处细节
            case nameof(MainViewModel.PreviewLeftItem):
                if (_observedViewModel?.PreviewLeftItem?.ParentGroup is { } current && !ReferenceEquals(current, _previewedGroup))
                {
                    _previewedGroup = current;
                    ResetZoom();
                }

                break;

            case nameof(MainViewModel.PreviewRightItem):
                if (_observedViewModel?.PreviewRightItem is { } item)
                {
                    // 切换组时缩略图条的内容尚未更新，等布局完成后再定位
                    Dispatcher.UIThread.Post(() => Filmstrip.ScrollIntoView(item), DispatcherPriority.Loaded);
                }

                break;

            case nameof(MainViewModel.IsScanning):
            case nameof(MainViewModel.IsProgressIndeterminate):
            case nameof(MainViewModel.ScanProgressPercent):
            case nameof(MainViewModel.IsRecycling):
            case nameof(MainViewModel.IsDownloadingUpdate):
            case nameof(MainViewModel.DownloadUpdateProgress):
                UpdateTaskbarProgress();
                break;
        }
    }

    private void UpdateTaskbarProgress()
    {
        nint hwnd = TryGetPlatformHandle()?.Handle ?? 0;
        if (hwnd == 0)
        {
            return;
        }

        if (_observedViewModel is not { } vm)
        {
            _taskbarProgress.Clear(hwnd);
            return;
        }

        if (vm.IsScanning)
        {
            if (vm.IsProgressIndeterminate)
            {
                _taskbarProgress.SetIndeterminate(hwnd);
            }
            else
            {
                const ulong Scale = 1000;
                ulong completed = (ulong)Math.Clamp(Math.Round(vm.ScanProgressPercent * 10.0), 0, Scale);
                _taskbarProgress.SetValue(hwnd, completed, Scale);
            }
        }
        else if (vm.IsRecycling)
        {
            _taskbarProgress.SetIndeterminate(hwnd);
        }
        else if (vm.IsDownloadingUpdate)
        {
            ulong completed = (ulong)Math.Clamp(vm.DownloadUpdateProgress, 0, 100);
            _taskbarProgress.SetValue(hwnd, completed, 100);
        }
        else
        {
            _taskbarProgress.Clear(hwnd);
        }
    }

    // 缩略图大小变化会改变每一行的高度，布局后将原先位于顶部的组重新对齐到顶部
    private void KeepResultsScrollAnchor()
    {
        if (_scrollAnchorGroup is not null
            || ResultsList.FindDescendantOfType<ScrollViewer>() is not { } viewer
            || viewer.Offset.Y <= 0)
        {
            return;
        }

        _scrollAnchorGroup = ResultsList.GetRealizedContainers()
            .Where(c => c.TranslatePoint(new Point(0, c.Bounds.Height), viewer) is { Y: > 0 })
            .MinBy(c => c.TranslatePoint(default, viewer)?.Y)
            ?.DataContext as DuplicateGroupViewModel;

        if (_scrollAnchorGroup is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_scrollAnchorGroup is { } group && ResultsList.Items.Contains(group))
            {
                ResultsList.UpdateLayout();
                ResultsList.ScrollIntoView(group);
                ResultsList.UpdateLayout();

                if (ResultsList.ContainerFromItem(group)?.TranslatePoint(default, viewer) is { } position)
                {
                    viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + position.Y);
                }
            }

            _scrollAnchorGroup = null;
        }, DispatcherPriority.Loaded);
    }

    // 虚拟化列表复用行时，避免沿用上一组的横向滚动位置
    private void OnGroupScrollViewerDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is ScrollViewer viewer)
        {
            viewer.Offset = default;
        }
    }

    private void OnResultsPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control)
        {
            return;
        }

        e.Handled = true;

        // 触摸板会连续产生很小的滚动量，累积满一格才切换一档
        _pendingZoomDelta += e.Delta.Y;
        if (Math.Abs(_pendingZoomDelta) >= 1)
        {
            _observedViewModel?.StepThumbnailZoomCommand.Execute(_pendingZoomDelta > 0 ? "1" : "-1");
            _pendingZoomDelta = 0;
        }
    }

    private void OnWindowPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        if (vm.IsConfirmRecycleOpen)
        {
            if (e.Key == Key.Escape)
            {
                vm.CancelConfirmRecycleCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key is Key.Enter or Key.Return)
            {
                if (vm.ConfirmRecycleCommand.CanExecute(null))
                {
                    vm.ConfirmRecycleCommand.Execute(null);
                }

                e.Handled = true;
            }

            return;
        }

        if (vm.IsPreviewOpen && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = HandlePreviewKey(vm, e.Key);
        }
    }

    private static bool HandlePreviewKey(MainViewModel vm, Key key)
    {
        switch (key)
        {
            case Key.Left or Key.Right:
                vm.ShiftPreviewComparisonCommand.Execute(key == Key.Left ? "-1" : "1");
                return true;

            case Key.Up or Key.Down:
                string direction = key == Key.Up ? "-1" : "1";
                if (vm.ShiftPreviewGroupCommand.CanExecute(direction))
                {
                    vm.ShiftPreviewGroupCommand.Execute(direction);
                }

                return true;

            case Key.D1 or Key.NumPad1:
                vm.PreviewLeftItem?.KeepOnlyCommand.Execute(null);
                return true;

            case Key.D2 or Key.NumPad2:
                vm.PreviewRightItem?.KeepOnlyCommand.Execute(null);
                return true;

            default:
                return false;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.Escape && DataContext is MainViewModel vm)
        {
            if (vm.IsPreviewOpen)
            {
                vm.ClosePreviewCommand.Execute(null);
                e.Handled = true;
            }
        }

        base.OnKeyDown(e);
    }

    private async void OnAddImagesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsIdle)
        {
            return;
        }

        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要检查重复的图片（可多选）",
            AllowMultiple = true,
            FileTypeFilter =
            [
                SupportedImagesFileType,
                FilePickerFileTypes.All
            ]
        });

        if (files.Count > 0)
        {
            IEnumerable<string> paths = files
                .Select(f => f.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))!;
            vm.AddPaths(paths);
        }
    }

    private async void OnAddFoldersClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsIdle)
        {
            return;
        }

        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择要检查的图片文件夹（可多选）",
            AllowMultiple = true
        });

        if (folders.Count > 0)
        {
            IEnumerable<string> paths = folders
                .Select(d => d.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))!;
            vm.AddPaths(paths);
        }
    }

    private bool CanAcceptDrop(DragEventArgs e)
        => DataContext is MainViewModel { IsIdle: true } && e.DataTransfer.TryGetFiles() is { Length: > 0 };

    private void OnWindowDragEnter(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = CanAcceptDrop(e);
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        bool canAccept = CanAcceptDrop(e);
        e.DragEffects = canAccept ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.IsVisible = canAccept;
        e.Handled = true;
    }

    private void OnWindowDragLeave(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
    }

    private void OnWindowDrop(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;

        if (DataContext is not MainViewModel { IsIdle: true } vm)
        {
            return;
        }

        if (e.DataTransfer.TryGetFiles() is { Length: > 0 } storageItems)
        {
            IEnumerable<string> localPaths = storageItems
                .Select(item => item.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))!;
            vm.AddPaths(localPaths);
        }

        e.Handled = true;
    }

    private void OnThumbnailHostAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control host)
        {
            BindThumbnailHost(host, host.DataContext as DuplicateItemViewModel);
        }
    }

    private void OnThumbnailHostDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control host)
        {
            BindThumbnailHost(host, null);
        }
    }

    // 虚拟化列表复用控件时只会更换 DataContext，不会重新附加到可视化树
    private void OnThumbnailHostDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is Control host && host.IsAttachedToVisualTree())
        {
            BindThumbnailHost(host, host.DataContext as DuplicateItemViewModel);
        }
    }

    private void BindThumbnailHost(Control host, DuplicateItemViewModel? item)
    {
        _thumbnailHosts.Remove(host, out DuplicateItemViewModel? previous);

        if (item is not null && _observedViewModel is { } vm)
        {
            _thumbnailHosts[host] = item;
            item.AcquireThumbnail(vm.ThumbnailLoader);
        }

        previous?.ReleaseThumbnail();
    }

    private void OnFilmstripItemTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: DuplicateItemViewModel item } tile)
        {
            return;
        }

        // 缩略图上的勾选按钮自身已处理点击，避免触发对比切换
        for (Visual? v = e.Source as Visual; v is not null; v = v.GetVisualParent())
        {
            if (ReferenceEquals(v, tile))
            {
                _observedViewModel?.ComparePreviewItemCommand.Execute(item);
                return;
            }

            if (v is Button)
            {
                return;
            }
        }
    }

    private async void OnCopyPathClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: DuplicateItemViewModel itemVm } && Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(itemVm.FilePath);
            if (DataContext is MainViewModel vm)
            {
                vm.StatusMessage = $"已复制路径：{itemVm.FilePath}";
            }
        }
    }

    private void OnDuplicateCardTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: DuplicateItemViewModel itemVm } card)
        {
            return;
        }

        // 按钮与复选框自身已处理点击；弹出层（如详细信息面板）中的点击会经逻辑树冒泡到卡片，
        // 但其视觉树不在卡片之内，同样忽略
        for (Visual? v = e.Source as Visual; v is not null; v = v.GetVisualParent())
        {
            if (ReferenceEquals(v, card))
            {
                itemVm.IsKeep = !itemVm.IsKeep;
                return;
            }

            if (v is Button)
            {
                return;
            }
        }
    }

    private Panel CanvasFor(object? host) => ReferenceEquals(host, FullRightHost) ? FullRightCanvas : FullLeftCanvas;

    private void OnFullPreviewPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not Border host || e.Delta.Y == 0)
        {
            return;
        }

        ZoomAt(host, e.GetPosition(host), e.Delta.Y > 0);
        e.Handled = true;
    }

    private void ZoomAt(Border host, Point positionInHost, bool zoomIn)
    {
        Panel canvas = CanvasFor(host);
        Point cursor = positionInHost - canvas.Bounds.Position;
        double newZoom = Math.Clamp(zoomIn ? _zoom * ZoomStep : _zoom / ZoomStep, 1, MaxZoom);

        if (Math.Abs(newZoom - 1) < 0.001)
        {
            ResetZoom();
            return;
        }

        Vector cursorVec = new(cursor.X, cursor.Y);
        _panOffset = cursorVec - (cursorVec - _panOffset) * (newZoom / _zoom);
        _zoom = newZoom;
        ApplyZoom(canvas.Bounds.Size);
    }

    private void OnFullPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border host || _zoom <= 1 || !e.GetCurrentPoint(host).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _panStartPoint = e.GetPosition(host);
        _panStartOffset = _panOffset;
        e.Pointer.Capture(host);
        host.Cursor = new Cursor(StandardCursorType.SizeAll);
    }

    private void OnFullPreviewPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not Border host || _panStartPoint is not { } start)
        {
            return;
        }

        _panOffset = _panStartOffset + (e.GetPosition(host) - start);
        ApplyZoom(CanvasFor(host).Bounds.Size);
    }

    private void OnFullPreviewPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is Border host && _panStartPoint is not null)
        {
            _panStartPoint = null;
            e.Pointer.Capture(null);
            host.Cursor = Cursor.Default;
        }
    }

    // 两侧使用同一组缩放/平移参数，保证同步对比同一区域
    private void ApplyZoom(Size viewport)
    {
        double minX = viewport.Width * (1 - _zoom);
        double minY = viewport.Height * (1 - _zoom);
        _panOffset = new Vector(
            Math.Clamp(_panOffset.X, Math.Min(minX, 0), 0),
            Math.Clamp(_panOffset.Y, Math.Min(minY, 0), 0));

        var matrix = new Matrix(_zoom, 0, 0, _zoom, _panOffset.X, _panOffset.Y);
        FullLeftCanvas.RenderTransform = new MatrixTransform(matrix);
        FullRightCanvas.RenderTransform = new MatrixTransform(matrix);
    }

    private void ResetZoom()
    {
        _zoom = 1;
        _panOffset = default;
        _panStartPoint = null;
        FullLeftCanvas.RenderTransform = null;
        FullRightCanvas.RenderTransform = null;
    }
}
