using System;
using System.IO;
using Avalonia;
using Avalonia.Styling;
using TwinPix.Models;

namespace TwinPix.Services;

public static class ThemeService
{
    private static readonly string SettingsFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TwinPix",
        "theme.txt");

    public static AppThemeMode Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath)
                && Enum.TryParse(File.ReadAllText(SettingsFilePath).Trim(), ignoreCase: true, out AppThemeMode mode))
            {
                return mode;
            }
        }
        catch
        {
            // 读取失败时回退为跟随系统
        }

        return AppThemeMode.System;
    }

    public static void Save(AppThemeMode mode)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFilePath)!);
            File.WriteAllText(SettingsFilePath, mode.ToString());
        }
        catch
        {
            // 保存失败不影响当前会话的主题切换
        }
    }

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
