using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace TwinPix.Services;

/// <summary>
/// 管理按需下载的相似照片模型（facebook/dinov2-small 的 8 位量化 ONNX 版本）。
/// </summary>
public static class SimilarityModelService
{
    public const long SizeBytes = 24_446_700;

    private const string Sha256 = "c179f8f7f592449c4c1bca4cd124a7538021428c5ffb89afde9503935b197efb";
    private const string DownloadPath = "/onnx-community/dinov2-small/resolve/8b1f705a3a7f6f062f6bdd21986c1583d3ef105d/onnx/model_quantized.onnx";

    // 部分网络无法访问 Hugging Face，失败时改用镜像；两处下载的内容都必须通过同一哈希校验
    private static readonly string[] Hosts = ["https://huggingface.co", "https://hf-mirror.com"];

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private static readonly string TempPath = ModelPath + ".download";

    /// <summary>
    /// 位于用户数据目录而非程序目录，应用更新后无需重新下载；文件名包含哈希，更换模型后旧文件不会被误用。
    /// </summary>
    public static string ModelPath => Path.Combine(SettingsService.DataDirectory, "models", $"dinov2-small-{Sha256[..8]}.onnx");

    public static bool IsInstalled => new FileInfo(ModelPath) is { Exists: true, Length: SizeBytes };

    /// <summary>
    /// 下载并校验模型，全部完成后才会出现在 <see cref="ModelPath"/>。
    /// </summary>
    public static async Task DownloadAsync(IProgress<int>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ModelPath)!);

        using var client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = ConnectTimeout })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        try
        {
            for (int i = 0; ; i++)
            {
                try
                {
                    await DownloadToTempAsync(client, Hosts[i] + DownloadPath, progress, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch when (i < Hosts.Length - 1 && !cancellationToken.IsCancellationRequested)
                {
                    // 换用下一个下载源
                }
            }

            File.Move(TempPath, ModelPath, overwrite: true);
        }
        finally
        {
            TryDelete(TempPath);
        }
    }

    /// <summary>
    /// 移除无法加载的模型，使其可以重新下载。
    /// </summary>
    public static void Remove() => TryDelete(ModelPath);

    private static async Task DownloadToTempAsync(
        HttpClient client,
        string url,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        // 每收到一段数据就重新计时，网速慢时不会中断，连接卡住时能及时退出
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stallCts.CancelAfter(StallTimeout);

        using HttpResponseMessage response = await client
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stallCts.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using Stream source = await response.Content.ReadAsStreamAsync(stallCts.Token).ConfigureAwait(false);
        await using var target = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        byte[] buffer = new byte[128 * 1024];
        long received = 0;
        int lastPercent = -1;

        while (true)
        {
            stallCts.CancelAfter(StallTimeout);
            int read = await source.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            received += read;
            if (received > SizeBytes)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

            int percent = (int)(received * 100 / SizeBytes);
            if (percent != lastPercent)
            {
                lastPercent = percent;
                progress?.Report(percent);
            }
        }

        if (received != SizeBytes || !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(Sha256)))
        {
            throw new InvalidDataException("模型文件校验失败");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 残留文件会在下次下载时被覆盖
        }
    }
}
