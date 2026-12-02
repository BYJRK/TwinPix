using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TwinPix.Views;

public partial class ExitConfirmDialog : Window
{
    public ExitConfirmDialog()
        : this(0)
    {
    }

    public ExitConfirmDialog(int unresolvedGroupCount)
    {
        InitializeComponent();

        MessageTextBlock.Text = $"还有 {unresolvedGroupCount:N0} 组重复图片尚未处理。";
        Opened += (_, _) => CancelButton.Focus();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }

    private void OnConfirmExitClick(object? sender, RoutedEventArgs e)
    {
        Close(true);
    }
}
