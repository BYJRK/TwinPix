using System;
using System.IO;
using System.Text.Json.Serialization;
using Tomlyn;
using Tomlyn.Serialization;
using TwinPix.Models;

namespace TwinPix.Services;

public static class SettingsService
{
    private static readonly object WriteLock = new();

    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TwinPix");

    private static readonly string SettingsFilePath = Path.Combine(SettingsDirectory, "settings.toml");

    // 早期版本仅保存主题的纯文本文件，首次加载时迁移
    private static readonly string LegacyThemeFilePath = Path.Combine(SettingsDirectory, "theme.txt");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string toml = File.ReadAllText(SettingsFilePath);
                return TomlSerializer.Deserialize(toml, SettingsTomlContext.Default.AppSettings) ?? new AppSettings();
            }

            if (File.Exists(LegacyThemeFilePath))
            {
                var migrated = new AppSettings();
                migrated.Appearance.Theme = File.ReadAllText(LegacyThemeFilePath).Trim();
                if (Save(migrated))
                {
                    File.Delete(LegacyThemeFilePath);
                }

                return migrated;
            }
        }
        catch
        {
            // 配置损坏或读取失败时使用默认值
        }

        return new AppSettings();
    }

    public static bool Save(AppSettings settings)
    {
        try
        {
            string toml = TomlSerializer.Serialize(settings, SettingsTomlContext.Default.AppSettings);

            lock (WriteLock)
            {
                Directory.CreateDirectory(SettingsDirectory);
                string tempPath = SettingsFilePath + ".tmp";
                File.WriteAllText(tempPath, toml);
                File.Move(tempPath, SettingsFilePath, overwrite: true);
            }

            return true;
        }
        catch
        {
            // 保存失败不影响当前会话
            return false;
        }
    }
}

[TomlSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[TomlSerializable(typeof(AppSettings))]
internal partial class SettingsTomlContext : TomlSerializerContext
{
}
