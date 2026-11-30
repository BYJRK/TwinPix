using Avalonia;
using Avalonia.Styling;
using TwinPix.Models;

namespace TwinPix.Services;

public static class ThemeService
{
    public static void Apply(AppThemeMode mode)
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = mode switch
            {
                AppThemeMode.Light => ThemeVariant.Light,
                AppThemeMode.Dark => ThemeVariant.Dark,
                _ => ThemeVariant.Default
            };
        }
    }
}
