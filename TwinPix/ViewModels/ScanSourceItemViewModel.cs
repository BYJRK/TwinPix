using System;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace TwinPix.ViewModels;

public sealed partial class ScanSourceItemViewModel : ObservableObject
{
    private readonly Action<ScanSourceItemViewModel> _onRemove;

    public ScanSourceItemViewModel(string fullPath, bool isDirectory, Action<ScanSourceItemViewModel> onRemove)
    {
        FullPath = fullPath;
        IsDirectory = isDirectory;
        _onRemove = onRemove;

        string trimmed = Path.TrimEndingDirectorySeparator(fullPath);
        string name = Path.GetFileName(trimmed);
        DisplayName = string.IsNullOrEmpty(name) ? fullPath : name;
    }

    public string FullPath { get; }

    public string DisplayName { get; }

    public bool IsDirectory { get; }

    public string TypeBadge => IsDirectory ? "文件夹" : "图片";

    [RelayCommand]
    private void Remove() => _onRemove(this);
}
