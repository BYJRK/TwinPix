using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace TwinPix.Services;

/// <summary>
/// 面向虚拟化列表的异步限流缩略图解码，以及缩略图与全屏预览图的有界内存缓存。
/// </summary>
public sealed class ThumbnailLoaderService
{
    private const long MaxThumbnailBytes = 192L * 1024 * 1024;

    // 全屏预览图每张约 20 MB，仅保留最近几张，使同组图片来回切换时无需重新解码
    private const long MaxPreviewBytes = 128L * 1024 * 1024;

    private static readonly uint[] DecodeSizes = [256, 512, 1024];

    private readonly SemaphoreSlim _decodeGate = new(
        Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
        Math.Clamp(Environment.ProcessorCount / 2, 2, 6));

    private readonly SemaphoreSlim _previewGate = new(2, 2);
    private readonly BitmapCache _thumbnails = new(MaxThumbnailBytes);
    private readonly BitmapCache _previews = new(MaxPreviewBytes);

    /// <summary>
    /// 当前缩略图解码的最大边长（物理像素）。
    /// </summary>
    public uint ThumbnailDecodeSize { get; private set; } = DecodeSizes[0];

    /// <summary>
    /// 按显示尺寸选择解码档位，返回档位是否变化。分档可避免缩放过程中反复解码。
    /// </summary>
    public bool SetThumbnailDisplaySize(double physicalPixels)
    {
        uint size = DecodeSizes[^1];
        foreach (uint candidate in DecodeSizes)
        {
            if (candidate >= physicalPixels)
            {
                size = candidate;
                break;
            }
        }

        bool changed = size != ThumbnailDecodeSize;
        ThumbnailDecodeSize = size;
        return changed;
    }

    public WriteableBitmap? GetCachedThumbnail(string filePath, uint size) => _thumbnails.Get(filePath, size);

    public WriteableBitmap? GetCachedPreview(string filePath, uint size) => _previews.Get(filePath, size);

    public Task<WriteableBitmap?> LoadThumbnailAsync(string filePath, uint size, CancellationToken cancellationToken = default)
        => LoadAsync(_thumbnails, _decodeGate, filePath, size, cancellationToken);

    public Task<WriteableBitmap?> LoadPreviewAsync(string filePath, uint size, CancellationToken cancellationToken = default)
        => LoadAsync(_previews, _previewGate, filePath, size, cancellationToken);

    public void RemoveFromCache(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            _thumbnails.Remove(path);
            _previews.Remove(path);
        }
    }

    public void ClearPreviews() => _previews.Clear();

    public void Clear()
    {
        _thumbnails.Clear();
        _previews.Clear();
    }

    private static async Task<WriteableBitmap?> LoadAsync(
        BitmapCache cache,
        SemaphoreSlim gate,
        string filePath,
        uint size,
        CancellationToken cancellationToken)
    {
        if (cache.Get(filePath, size) is { } cached)
        {
            return cached;
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cache.Get(filePath, size) is { } loaded)
            {
                return loaded;
            }

            WriteableBitmap? decoded = await Task.Run(
                () => MagickImageService.DecodeBitmap(filePath, size),
                cancellationToken).ConfigureAwait(false);

            if (decoded is not null)
            {
                cache.Store(filePath, size, decoded);
            }

            return decoded;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 按像素内存占用限制总量的线程安全 LRU 缓存。
    /// </summary>
    private sealed class BitmapCache(long maxBytes)
    {
        private readonly record struct Entry(string Path, uint Size, WriteableBitmap Bitmap, long Bytes);

        private readonly Lock _lock = new();
        private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly LinkedList<Entry> _lru = new();
        private long _totalBytes;

        public WriteableBitmap? Get(string path, uint minimumSize)
        {
            lock (_lock)
            {
                if (!_map.TryGetValue(path, out LinkedListNode<Entry>? node) || node.Value.Size < minimumSize)
                {
                    return null;
                }

                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Bitmap;
            }
        }

        public void Store(string path, uint size, WriteableBitmap bitmap)
        {
            long bytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
            lock (_lock)
            {
                RemoveCore(path);
                _map[path] = _lru.AddFirst(new Entry(path, size, bitmap, bytes));
                _totalBytes += bytes;

                while (_totalBytes > maxBytes && _lru.Count > 1)
                {
                    RemoveCore(_lru.Last!.Value.Path);
                }
            }
        }

        public void Remove(string path)
        {
            lock (_lock)
            {
                RemoveCore(path);
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _map.Clear();
                _lru.Clear();
                _totalBytes = 0;
            }
        }

        private void RemoveCore(string path)
        {
            if (_map.Remove(path, out LinkedListNode<Entry>? node))
            {
                _lru.Remove(node);
                _totalBytes -= node.Value.Bytes;
            }
        }
    }
}
