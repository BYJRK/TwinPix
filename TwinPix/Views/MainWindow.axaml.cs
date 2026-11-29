using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TwinPix.Services;
using TwinPix.ViewModels;

namespace TwinPix.Views;

public partial class MainWindow : Window
{
    private static readonly FilePickerFileType SupportedImagesFileType = new("受支持的图片格式 (WebP, JXL, AVIF, PNG, JPG...)")
    {
        Patterns = ImageFormatCatalog.FilePickerPatterns.ToArray()
    };

    public MainWindow()
    {
        InitializeComponent();

        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MainViewModel vm)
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

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        if (DataContext is MainViewModel { IsIdle: true } && e.DataTransfer.TryGetFiles() is { Length: > 0 })
        {
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void OnWindowDrop(object? sender, DragEventArgs e)
    {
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
}