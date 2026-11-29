using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using TwinPix.Services;
using TwinPix.ViewModels;

namespace TwinPix.Views;

public partial class MainWindow : Window
{
    private const double DefaultPreviewDrawerHeight = 280;
    private const double MinPreviewDrawerHeight = 160;
    private const double MaxZoom = 20;
    private const double ZoomStep = 1.2;

    private static readonly FilePickerFileType SupportedImagesFileType = new("受支持的图片格式 (WebP, JXL, AVIF, PNG, JPG...)")
    {
        Patterns = ImageFormatCatalog.FilePickerPatterns.ToArray()
    };

    private MainViewModel? _observedViewModel;
    private double _previewDrawerHeight = DefaultPreviewDrawerHeight;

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
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsPreviewOpen):
                UpdatePreviewRow(_observedViewModel?.IsPreviewOpen == true);
                break;
            case nameof(MainViewModel.IsPreviewFullScreen):
            case nameof(MainViewModel.PreviewLeftItem):
            case nameof(MainViewModel.PreviewRightItem):
                ResetZoom();
                break;
        }
    }

    // 抽屉打开时使用像素行高以便 GridSplitter 拖动调整，关闭时记住高度并收起
    private void UpdatePreviewRow(bool isOpen)
    {
        RowDefinition previewRow = ResultsGrid.RowDefinitions[2];
        if (isOpen)
        {
            previewRow.MinHeight = MinPreviewDrawerHeight;
            previewRow.Height = new GridLength(_previewDrawerHeight, GridUnitType.Pixel);
        }
        else
        {
            if (previewRow.ActualHeight >= MinPreviewDrawerHeight)
            {
                _previewDrawerHeight = previewRow.ActualHeight;
            }

            previewRow.MinHeight = 0;
            previewRow.Height = GridLength.Auto;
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

        if (vm.IsPreviewOpen && e.Key is Key.Left or Key.Right && e.KeyModifiers == KeyModifiers.None)
        {
            if (!vm.IsPreviewFullScreen && IsFocusInArrowKeyConsumer())
            {
                return;
            }

            vm.ShiftPreviewComparisonCommand.Execute(e.Key == Key.Left ? "-1" : "1");
            e.Handled = true;
        }
    }

    private bool IsFocusInArrowKeyConsumer()
    {
        return FocusManager?.GetFocusedElement() is Visual focused
            && (focused.FindAncestorOfType<Slider>(includeSelf: true) is not null
                || focused.FindAncestorOfType<ComboBox>(includeSelf: true) is not null
                || focused.FindAncestorOfType<TextBox>(includeSelf: true) is not null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.Escape && DataContext is MainViewModel vm)
        {
            if (vm.IsPreviewFullScreen)
            {
                vm.ExitPreviewFullScreenCommand.Execute(null);
                e.Handled = true;
            }
            else if (vm.IsPreviewOpen)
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

    private void OnDuplicateCardAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control { DataContext: DuplicateItemViewModel itemVm }
            && DataContext is MainViewModel mainVm)
        {
            _ = itemVm.EnsureThumbnailLoadedAsync(mainVm.ThumbnailLoader);
        }
    }

    private void OnDuplicateCardTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: DuplicateItemViewModel itemVm } card)
        {
            return;
        }

        // 按钮与复选框自身已处理点击，仅响应卡片空白区域
        for (Visual? v = e.Source as Visual; v is not null && !ReferenceEquals(v, card); v = v.GetVisualParent())
        {
            if (v is Button)
            {
                return;
            }
        }

        itemVm.IsKeep = !itemVm.IsKeep;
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
