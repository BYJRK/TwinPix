using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace TwinPix.Services;

/// <summary>
/// 面向虚拟化列表的异步限流缩略图解码与有界内存 LRU 缓存（纯内存按需使用，防止海量图片撑满内存）。
/// </summary>
public sealed class ThumbnailLoaderService
{
    private const int MaxThumbEntries = 480;
    private const uint DefaultThumbnailMaxSize = 180;

    private readonly SemaphoreSlim _decodeGate = new(
        Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
        Math.Clamp(Environment.ProcessorCount / 2, 2, 6));

    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Path, WriteableBitmap Bitmap)>> _map;
    private readonly LinkedList<(string Path, WriteableBitmap Bitmap)> _lruList = new();

    public ThumbnailLoaderService()
    {
        StringComparer comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        _map = new Dictionary<string, LinkedListNode<(string Path, WriteableBitmap Bitmap)>>(MaxThumbEntries, comparer);
    }

    public bool TryGetCachedThumbnail(string filePath, out WriteableBitmap? bitmap)
    {
        lock (_cacheLock)
        {
            if (_map.TryGetValue(filePath, out var node))
            {
                _lruList.Remove(node);
                _lruList.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }

        bitmap = null;
        return false;
    }

    public async Task<WriteableBitmap?> LoadThumbnailAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (TryGetCachedThumbnail(filePath, out WriteableBitmap? cached))
        {
            return cached;
        }

        await _decodeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetCachedThumbnail(filePath, out cached))
            {
                return cached;
            }

            WriteableBitmap? decoded = await Task.Run(
                () => MagickImageService.DecodeBitmap(filePath, DefaultThumbnailMaxSize),
                cancellationToken).ConfigureAwait(false);

            if (decoded is not null)
            {
                StoreThumbnail(filePath, decoded);
            }

            return decoded;
        }
        finally
        {
            _decodeGate.Release();
        }
    }

    public Task<WriteableBitmap?> LoadLargePreviewAsync(
        string filePath,
        uint maxDimension = 1280,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => MagickImageService.DecodeBitmap(filePath, maxDimension), cancellationToken);
    }

    public void RemoveFromCache(IEnumerable<string> paths)
    {
        lock (_cacheLock)
        {
            foreach (string path in paths)
            {
                if (_map.Remove(path, out var node))
                {
                    _lruList.Remove(node);
                }
            }
        }
    }

    public void Clear()
    {
        lock (_cacheLock)
        {
            _map.Clear();
            _lruList.Clear();
        }
    }

    private void StoreThumbnail(string filePath, WriteableBitmap bitmap)
    {
        lock (_cacheLock)
        {
            if (_map.TryGetValue(filePath, out var existing))
            {
                _lruList.Remove(existing);
                existing.Value = (filePath, bitmap);
                _lruList.AddFirst(existing);
                return;
            }

            while (_map.Count >= MaxThumbEntries && _lruList.Last is { } oldest)
            {
                _lruList.RemoveLast();
                _map.Remove(oldest.Value.Path);
            }

            var node = new LinkedListNode<(string Path, WriteableBitmap Bitmap)>((filePath, bitmap));
            _lruList.AddFirst(node);
            _map[filePath] = node;
        }
    }
}
