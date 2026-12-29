using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Threading;
using Avalonia.Media.Imaging;
using ImageMagick;
using Microsoft.Win32.SafeHandles;
using TwinPix.Models;

namespace TwinPix.Services;

public readonly record struct DecodedImageInfo(int Width, int Height, string FormatName);

/// <summary>
/// 封装 Magick.NET 的全格式解码、元数据读取、灰度下采样与 Avalonia 位图转换服务。
/// </summary>
public static class MagickImageService
{
    // 更大的文件以解码耗时为主，读入内存几乎没有收益，却会让每个线程长期占用一块大缓冲区
    private const long MaxInMemoryFileBytes = 8 * 1024 * 1024;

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
        out DecodedImageInfo info,
        out ulong perceptualHash)
    {
        info = default;
        perceptualHash = 0UL;

        try
        {
            using MagickImage? image = DecodeForAnalysis(filePath, out info);
            if (image is null)
            {
                return false;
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
    /// 解码并写入 <see cref="ImageEmbedder"/> 所需的输入：按通道排列、以 ImageNet 均值与方差标准化的 RGB 像素。
    /// </summary>
    public static unsafe bool TryReadEmbedderInput(
        string filePath,
        Span<float> destination,
        out DecodedImageInfo info,
        out DateTime? captureTime)
    {
        info = default;
        captureTime = null;

        try
        {
            using MagickImage? image = DecodeForAnalysis(filePath, out info);
            if (image is null)
            {
                return false;
            }

            captureTime = ParseCaptureTime(image.GetAttribute("exif:DateTimeOriginal"));

            const uint Size = ImageEmbedder.InputSize;
            image.FilterType = FilterType.Triangle;
            image.Resize(new MagickGeometry(Size, Size) { IgnoreAspectRatio = true });
            if (image.ColorSpace != ColorSpace.sRGB)
            {
                image.ColorSpace = ColorSpace.sRGB;
            }

            using IUnsafePixelCollection<byte> pixels = image.GetPixelsUnsafe();
            byte* src = (byte*)pixels.GetAreaPointer(0, 0, Size, Size);
            int channels = (int)pixels.Channels;
            int pixelCount = (int)(Size * Size);
            ReadOnlySpan<float> mean = [0.485f, 0.456f, 0.406f];
            ReadOnlySpan<float> deviation = [0.229f, 0.224f, 0.225f];

            for (int channel = 0; channel < 3; channel++)
            {
                // 单通道灰度图的三个颜色分量相同
                int offset = channels >= 3 ? channel : 0;
                float scale = 1.0f / (255.0f * deviation[channel]);
                float bias = mean[channel] / deviation[channel];
                Span<float> plane = destination.Slice(channel * pixelCount, pixelCount);
                for (int i = 0; i < pixelCount; i++)
                {
                    plane[i] = (src[(i * channels) + offset] * scale) - bias;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static DateTime? ParseCaptureTime(string? exifValue)
        => DateTime.TryParseExact(
            exifValue?.Trim('\0', ' '),
            "yyyy:MM:dd HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out DateTime time)
            ? time
            : null;

    /// <summary>
    /// 解码为方向正确且不透明的缩小图像，并返回原始分辨率与格式；文件头无效时返回 null。
    /// </summary>
    private static MagickImage? DecodeForAnalysis(string filePath, out DecodedImageInfo info)
    {
        EnsureInitialized();
        info = default;
        byte[]? buffer = null;
        MagickImage? image = null;

        try
        {
            // ImageMagick 按路径打开文件时存在进程级串行区，会让多数线程空等；改为自行读入内存后再解码
            buffer = TryReadToPooledBuffer(filePath, out int fileLength);
            ReadOnlySpan<byte> fileData = buffer.AsSpan(0, fileLength);

            // 先读取文件头获取未缩放的真实宽高和格式
            var headerInfo = buffer is null ? new MagickImageInfo(filePath) : new MagickImageInfo(fileData);
            (int width, int height) = NormalizeOrientedDimensions(
                (int)headerInfo.Width,
                (int)headerInfo.Height,
                headerInfo.Orientation);
            info = new DecodedImageInfo(width, height, FormatCode(headerInfo.Format, filePath));

            if (width <= 0 || height <= 0)
            {
                return null;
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

            image = buffer is null
                ? new MagickImage(filePath, readSettings)
                : new MagickImage(fileData, readSettings);

            // 按 EXIF 旋转标记自动摆正，保证带旋转信息的手机原片与导出图一致
            image.AutoOrient();

            // 将透明通道统一合成到纯白底色，避免透明区域未定义 RGB 噪点干扰哈希并兼容 PNG<->JPG 比对
            if (image.HasAlpha)
            {
                image.BackgroundColor = MagickColors.White;
                image.Alpha(AlphaAction.Remove);
            }

            return image;
        }
        catch
        {
            image?.Dispose();
            throw;
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>
    /// 将适合内存解码的文件读入池化缓冲区；不适合时返回 null，由调用方按路径解码。
    /// </summary>
    private static byte[]? TryReadToPooledBuffer(string filePath, out int length)
    {
        length = 0;
        if (!ImageFormatCatalog.IsIdentifiableByContent(filePath))
        {
            return null;
        }

        using SafeFileHandle handle = File.OpenHandle(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileOptions.SequentialScan);

        long fileSize = RandomAccess.GetLength(handle);
        if (fileSize is 0 or > MaxInMemoryFileBytes)
        {
            return null;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)fileSize);
        try
        {
            int read;
            while (length < fileSize
                && (read = RandomAccess.Read(handle, buffer.AsSpan(length, (int)fileSize - length), length)) > 0)
            {
                length += read;
            }

            return buffer;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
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

            if (maxDimension <= 1024 && ImageFormatCatalog.IsJpegExtension(filePath))
            {
                uint hint = Math.Min(maxDimension * 2, 1024);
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
