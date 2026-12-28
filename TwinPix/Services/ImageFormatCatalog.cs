using System;
using System.Collections.Frozen;
using System.IO;

namespace TwinPix.Services;

public static class ImageFormatCatalog
{
    public static FrozenSet<string> SupportedExtensions { get; } = new[]
    {
        // 主流格式
        ".jpg", ".jpeg", ".jpe", ".jfif",
        ".png", ".bmp", ".dib", ".gif", ".tif", ".tiff", ".ico",
        // 新一代高压缩与现代格式
        ".webp", ".jxl", ".avif", ".heic", ".heif", ".qoi",
        // 专业设计、HDR 与 JPEG 2000
        ".psd", ".psb", ".tga", ".jp2", ".j2k", ".jpf", ".dds", ".exr", ".hdr",
        ".pbm", ".pgm", ".ppm", ".pnm", ".svg",
        // 常见相机 RAW 格式
        ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2", ".raf", ".pef", ".srw"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static FrozenSet<string> FilePickerPatterns { get; } = new[]
    {
        "*.jpg", "*.jpeg", "*.jpe", "*.jfif",
        "*.png", "*.webp", "*.jxl", "*.avif", "*.heic", "*.heif",
        "*.bmp", "*.gif", "*.tif", "*.tiff", "*.psd", "*.ico",
        "*.tga", "*.qoi", "*.jp2", "*.j2k", "*.dds", "*.exr", "*.hdr",
        "*.dng", "*.cr2", "*.cr3", "*.nef", "*.arw", "*.orf", "*.rw2", "*.raf"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsSupportedImageFile(string path)
    {
        ReadOnlySpan<char> ext = Path.GetExtension(path.AsSpan());
        if (ext.IsEmpty)
        {
            return false;
        }

        return SupportedExtensions.GetAlternateLookup<ReadOnlySpan<char>>().Contains(ext);
    }

    public static bool IsJpegExtension(ReadOnlySpan<char> path)
    {
        ReadOnlySpan<char> ext = Path.GetExtension(path);
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpe", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jfif", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 是否为仅凭文件内容即可可靠识别的常见格式。RAW、TGA 等需要借助扩展名识别，不能脱离路径解码。
    /// </summary>
    public static bool IsIdentifiableByContent(ReadOnlySpan<char> path)
    {
        ReadOnlySpan<char> ext = Path.GetExtension(path);
        return IsJpegExtension(path)
            || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatFileSize(long bytes)
    {
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F2} MB",
            _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
        };
    }
}
