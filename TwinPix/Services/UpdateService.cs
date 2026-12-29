using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace TwinPix.Services;

public sealed class UpdateService
{
    public const string GitHubRepoUrl = "https://github.com/BYJRK/TwinPix";
    public const string GitHubReleasesUrl = GitHubRepoUrl + "/releases";

    private readonly UpdateManager? _updateManager;

    public UpdateService()
    {
        try
        {
            // 直接读取最新正式 Release 的附件，不经过 GitHub API；匿名 API 每个 IP 每小时仅 60 次，共享代理出口下很容易耗尽
            var source = new SimpleWebSource(GitHubReleasesUrl + "/latest/download/");
            _updateManager = new UpdateManager(source);
        }
        catch
        {
            // 设计器或异常环境下安全降级为非安装模式
            _updateManager = null;
        }
    }

    public bool IsInstalled => _updateManager?.IsInstalled == true;

    public string CurrentVersion => ResolveCurrentVersion();

    public VelopackAsset? PendingRestartAsset => _updateManager is { IsInstalled: true } manager
        ? manager.UpdatePendingRestart
        : null;

    public Task<UpdateInfo?> CheckForUpdatesAsync()
    {
        if (_updateManager is not { IsInstalled: true } manager)
        {
            return Task.FromResult<UpdateInfo?>(null);
        }

        return manager.CheckForUpdatesAsync();
    }

    public Task DownloadUpdatesAsync(
        UpdateInfo updateInfo,
        Action<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_updateManager is not { IsInstalled: true } manager)
        {
            return Task.CompletedTask;
        }

        return manager.DownloadUpdatesAsync(updateInfo, progress, cancellationToken);
    }

    public void ApplyUpdatesAndRestart(UpdateInfo? updateInfo = null)
    {
        if (_updateManager is { IsInstalled: true } manager)
        {
            manager.ApplyUpdatesAndRestart(updateInfo?.TargetFullRelease);
        }
    }

    public static void OpenReleasesPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(GitHubReleasesUrl)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // 忽略外部浏览器启动失败
        }
    }

    private string ResolveCurrentVersion()
    {
        if (_updateManager is { IsInstalled: true, CurrentVersion: { } installedVersion })
        {
            return installedVersion.ToString();
        }

        Assembly assembly = typeof(UpdateService).Assembly;
        string? infoVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            int plusIndex = infoVersion.IndexOf('+');
            return plusIndex > 0 ? infoVersion[..plusIndex] : infoVersion;
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
