using System;
using System.IO;
using System.Threading;
using Avalonia.Media.Imaging;
using ImageMagick;
using TwinPix.Models;

namespace TwinPix.Services;

/// <summary>
/// 封装 Magick.NET 的全格式解码、元数据读取、灰度下采样与 Avalonia 位图转换服务。
/// </summary>
public static class MagickImageService
{
    private static int _initialized;

    /// <summary>
    /// 初始化 ImageMagick 运行时参数：关闭 OpenCL 与内部单图多线程，将多核吞吐完全交给外层并行调度器。
    /// </summary>
    public static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) == 1)
        {
            return;
        }

        OpenCL.IsEnabled = false;
        ResourceLimits.Thread = 1;
    }

    /// <summary>
    /// 仅读取文件头（不解码像素）获取原始视觉宽高与格式标识，用于 Exact 模式或快速探测。
    /// </summary>
    public static bool TryReadImageHeader(
        string filePath,
        out int width,
        out int height,
        out string formatName)
    {
        EnsureInitialized();
        try
        {
            var info = new MagickImageInfo(filePath);
            (width, height) = NormalizeOrientedDimensions((int)info.Width, (int)info.Height, info.Orientation);
            formatName = FormatCode(info.Format, filePath);
            return width > 0 && height > 0;
        }
        catch
        {
            width = 0;
            height = 0;
            formatName = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// 单次解码计算指定算法的 64-bit 感知哈希并同时返回原始真实分辨率与格式名，严格释放句柄与非托管内存。
    /// </summary>
    public static unsafe bool TryComputeImageHash(
        string filePath,
        HashAlgorithmKind algorithm,
        out int originalWidth,
        out int originalHeight,
        out string formatName,
        out ulong perceptualHash)
    {
        EnsureInitialized();
        originalWidth = 0;
        originalHeight = 0;
        formatName = string.Empty;
        perceptualHash = 0UL;

        try
        {
            // 先通过微秒级文件头 Ping 获取未缩放的真实宽高和格式
            var headerInfo = new MagickImageInfo(filePath);
            (originalWidth, originalHeight) = NormalizeOrientedDimensions(
                (int)headerInfo.Width,
                (int)headerInfo.Height,
                headerInfo.Orientation);
            formatName = FormatCode(headerInfo.Format, filePath);

            if (originalWidth <= 0 || originalHeight <= 0)
            {
                return false;
            }

            if (algorithm == HashAlgorithmKind.Exact)
            {
                return true;
            }

            var readSettings = new MagickReadSettings
            {
                FrameIndex = 0,
                FrameCount = 1
            };

            // 对超大 JPEG 启用 libjpeg-turbo 的 AVX2 IDCT 块级解码期降采样（提速 5~10 倍、大幅降低瞬时内存）
            if (headerInfo.Format is MagickFormat.Jpeg or MagickFormat.Jpg or MagickFormat.Pjpeg
                && (headerInfo.Width > 512 || headerInfo.Height > 512))
            {
                readSettings.SetDefine(MagickFormat.Jpeg, "size", "256x256");
            }

            using var image = new MagickImage(filePath, readSettings);

            // 按 EXIF 旋转标记自动摆正，保证带旋转信息的手机原片与导出图一致
            image.AutoOrient();

            // 将透明通道统一合成到纯白底色，避免透明区域未定义 RGB 噪点干扰哈希并兼容 PNG<->JPG 比对
            if (image.HasAlpha)
            {
                image.BackgroundColor = MagickColors.White;
                image.Alpha(AlphaAction.Remove);
            }

            (uint targetWidth, uint targetHeight) = algorithm switch
            {
                HashAlgorithmKind.PHash => (32u, 32u),
                HashAlgorithmKind.DHash => (9u, 8u),
                HashAlgorithmKind.MHash or HashAlgorithmKind.AHash => (8u, 8u),
                _ => (32u, 32u)
            };

            image.FilterType = FilterType.Triangle;
            image.Resize(new MagickGeometry(targetWidth, targetHeight) { IgnoreAspectRatio = true });
            image.Grayscale();

            int pixelCount = (int)(targetWidth * targetHeight);
            Span<byte> grayBuffer = stackalloc byte[pixelCount];

            using (IUnsafePixelCollection<byte> pixels = image.GetPixelsUnsafe())
            {
                IntPtr areaPtr = pixels.GetAreaPointer(0, 0, targetWidth, targetHeight);
                int channels = (int)pixels.Channels;

                if (channels == 1)
                {
                    new ReadOnlySpan<byte>((void*)areaPtr, pixelCount).CopyTo(grayBuffer);
                }
                else
                {
                    byte* src = (byte*)areaPtr;
                    for (int i = 0; i < pixelCount; i++)
                    {
                        grayBuffer[i] = src[i * channels];
                    }
                }
            }

            perceptualHash = algorithm switch
            {
                HashAlgorithmKind.PHash => SimdImageHasher.ComputePHash64(grayBuffer),
                HashAlgorithmKind.DHash => SimdImageHasher.ComputeDHash64(grayBuffer),
                HashAlgorithmKind.MHash => SimdImageHasher.ComputeMHash64(grayBuffer),
                HashAlgorithmKind.AHash => SimdImageHasher.ComputeAHash64(grayBuffer),
                _ => SimdImageHasher.ComputePHash64(grayBuffer)
            };

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 解码生成指定最大边长的 Avalonia WriteableBitmap（支持 WebP、JXL、AVIF、HEIC、PSD、RAW 等全部格式）。
    /// </summary>
    public static WriteableBitmap? DecodeBitmap(string filePath, uint maxDimension)
    {
        EnsureInitialized();
        try
        {
            var settings = new MagickReadSettings
            {
                FrameIndex = 0,
                FrameCount = 1
            };

            if (maxDimension <= 512 && ImageFormatCatalog.IsJpegExtension(filePath))
            {
                uint hint = maxDimension * 2;
                settings.SetDefine(MagickFormat.Jpeg, "size", $"{hint}x{hint}");
            }

            using var image = new MagickImage(filePath, settings);
            image.AutoOrient();

            if (image.Width > maxDimension || image.Height > maxDimension)
            {
                image.FilterType = FilterType.Triangle;
                image.Resize(new MagickGeometry(maxDimension, maxDimension)
                {
                    IgnoreAspectRatio = false
                });
            }

            return image.ToWriteableBitmap();
        }
        catch
        {
            return null;
        }
    }

    private static (int Width, int Height) NormalizeOrientedDimensions(
        int width,
        int height,
        ImageMagick.Orientation orientation)
    {
        return orientation is ImageMagick.Orientation.LeftTop
            or ImageMagick.Orientation.RightTop
            or ImageMagick.Orientation.RightBottom
            or ImageMagick.Orientation.LeftBottom
            ? (height, width)
            : (width, height);
    }

    private static string FormatCode(MagickFormat format, string filePath)
    {
        if (format != MagickFormat.Unknown)
        {
            string text = format.ToString().ToUpperInvariant();
            return text switch
            {
                "JPEG" or "JPG" or "PJPEG" => "JPG",
                "TIFF" or "TIF" or "TIFF64" => "TIFF",
                _ => text
            };
        }

        string ext = Path.GetExtension(filePath).TrimStart('.');
        return string.IsNullOrEmpty(ext) ? "IMG" : ext.ToUpperInvariant();
    }
}
