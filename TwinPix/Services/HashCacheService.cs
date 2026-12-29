using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Data.Sqlite;
using TwinPix.Models;

namespace TwinPix.Services;

public readonly record struct HashCacheStats(int ImageCount, long SizeBytes);

public readonly record struct CachedImage(
    int Width,
    int Height,
    string FormatName,
    ulong? ExactHash,
    ImageFeature? Feature);

/// <summary>
/// 图片哈希的本地 SQLite 缓存。缓存仅用于加速，任何读写失败都不得影响扫描本身。
/// </summary>
public sealed class HashCacheService(string? filePath = null)
{
    // 修改任何影响哈希或特征结果的逻辑（解码、缩放、灰度、哈希算法、模型）时必须递增，使旧缓存整体失效。
    // 仅新增列时递增后可像版本 1 一样迁移，保留已有结果
    private const int CacheVersion = 2;

    private readonly Lock _gate = new();

    private readonly string _filePath = filePath ?? Path.Combine(SettingsService.DataDirectory, "cache", "hashes.db");

    /// <summary>
    /// 打开一次扫描使用的缓存会话；缓存不可用时返回 null。
    /// </summary>
    public HashCacheSession? TryOpen(HashAlgorithmKind algorithm)
    {
        lock (_gate)
        {
            try
            {
                return new HashCacheSession(OpenConnection(), algorithm, DeleteFiles);
            }
            catch
            {
                return null;
            }
        }
    }

    public HashCacheStats GetStats()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    return default;
                }

                int count;
                using (SqliteConnection connection = OpenConnection())
                using (SqliteCommand command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM images";
                    count = Convert.ToInt32(command.ExecuteScalar());
                }

                return new HashCacheStats(count, new FileInfo(_filePath).Length);
            }
            catch
            {
                return default;
            }
        }
    }

    public bool Clear()
    {
        lock (_gate)
        {
            return DeleteFiles();
        }
    }

    internal static bool IsCorruption(SqliteException ex)
        => ex.SqliteErrorCode is 11 or 26; // SQLITE_CORRUPT / SQLITE_NOTADB

    private bool DeleteFiles()
    {
        try
        {
            File.Delete(_filePath);
            File.Delete(_filePath + "-journal");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private SqliteConnection OpenConnection()
    {
        try
        {
            return OpenConnectionCore();
        }
        catch (SqliteException ex) when (IsCorruption(ex) && DeleteFiles())
        {
            return OpenConnectionCore();
        }
    }

    private SqliteConnection OpenConnectionCore()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);

        // 关闭连接池，确保会话结束后立即释放文件句柄，否则无法删除缓存文件
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _filePath,
            Pooling = false
        }.ToString());

        try
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            int version = Convert.ToInt32(command.ExecuteScalar());
            if (version == 1)
            {
                command.CommandText = $"""
                    BEGIN IMMEDIATE;
                    ALTER TABLE images ADD COLUMN dinov2 BLOB;
                    ALTER TABLE images ADD COLUMN taken INTEGER;
                    PRAGMA user_version = {CacheVersion};
                    COMMIT;
                    """;
                command.ExecuteNonQuery();
            }
            else if (version != CacheVersion)
            {
                command.CommandText = $"""
                    BEGIN IMMEDIATE;
                    DROP TABLE IF EXISTS images;
                    CREATE TABLE images (
                        path TEXT PRIMARY KEY,
                        size INTEGER NOT NULL,
                        mtime INTEGER NOT NULL,
                        width INTEGER,
                        height INTEGER,
                        format TEXT,
                        exact INTEGER,
                        phash INTEGER,
                        dhash INTEGER,
                        mhash INTEGER,
                        ahash INTEGER,
                        dinov2 BLOB,
                        taken INTEGER
                    ) WITHOUT ROWID;
                    PRAGMA user_version = {CacheVersion};
                    COMMIT;
                    """;
                command.ExecuteNonQuery();
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}

/// <summary>
/// 单次扫描期间的缓存读写会话。写入可由多线程并发调用，按批落盘，中途取消时已完成的结果仍会保留。
/// </summary>
public sealed class HashCacheSession : IDisposable
{
    private const int WriteBatchSize = 256;

    private readonly record struct Entry(
        string Path,
        long SizeBytes,
        long LastWriteTicks,
        int? Width = null,
        int? Height = null,
        string? FormatName = null,
        ulong? ExactHash = null,
        ImageFeature? Feature = null);

    private readonly SqliteConnection _connection;
    private readonly string _featureColumn;
    private readonly Func<bool> _deleteFiles;
    private readonly Lock _pendingGate = new();
    private readonly Lock _connectionGate = new();
    private List<Entry> _pending = new(WriteBatchSize);
    private volatile bool _isBroken;
    private bool _isCorrupt;

    internal HashCacheSession(SqliteConnection connection, HashAlgorithmKind algorithm, Func<bool> deleteFiles)
    {
        _connection = connection;
        _deleteFiles = deleteFiles;
        _featureColumn = algorithm switch
        {
            HashAlgorithmKind.DinoV2 => "dinov2",
            HashAlgorithmKind.DHash => "dhash",
            HashAlgorithmKind.MHash => "mhash",
            HashAlgorithmKind.AHash => "ahash",
            // Exact 模式只使用 exact 列，不会写入感知哈希
            _ => "phash"
        };
    }

    /// <summary>
    /// 查询大小与修改时间均未变化的缓存项，以文件路径为键返回。
    /// </summary>
    public Dictionary<string, CachedImage> Load(
        IEnumerable<(string Path, long SizeBytes, DateTime LastWriteUtc)> files,
        CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, CachedImage>(StringComparer.Ordinal);

        lock (_connectionGate)
        {
            try
            {
                using SqliteCommand command = _connection.CreateCommand();
                command.CommandText = $"""
                    SELECT width, height, format, exact, {_featureColumn}, taken
                    FROM images
                    WHERE path = $path AND size = $size AND mtime = $mtime
                    """;
                SqliteParameter path = command.Parameters.Add("$path", SqliteType.Text);
                SqliteParameter size = command.Parameters.Add("$size", SqliteType.Integer);
                SqliteParameter mtime = command.Parameters.Add("$mtime", SqliteType.Integer);

                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    path.Value = file.Path;
                    size.Value = file.SizeBytes;
                    mtime.Value = file.LastWriteUtc.Ticks;

                    using SqliteDataReader reader = command.ExecuteReader();
                    if (reader.Read())
                    {
                        results[file.Path] = new CachedImage(
                            reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                            reader.IsDBNull(1) ? 0 : reader.GetInt32(1),
                            reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                            reader.IsDBNull(3) ? null : unchecked((ulong)reader.GetInt64(3)),
                            ReadFeature(reader));
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MarkBroken(ex);
            }
        }

        return results;
    }

    public void StoreExact(string path, long sizeBytes, DateTime lastWriteUtc, ulong exactHash)
        => Enqueue(new Entry(path, sizeBytes, lastWriteUtc.Ticks, ExactHash: exactHash));

    public void StorePerceptual(
        string path,
        long sizeBytes,
        DateTime lastWriteUtc,
        int width,
        int height,
        string formatName,
        ImageFeature feature)
        => Enqueue(new Entry(path, sizeBytes, lastWriteUtc.Ticks, width, height, formatName, Feature: feature));

    public void Dispose()
    {
        Write(_pending);
        _connection.Dispose();

        if (_isCorrupt)
        {
            _deleteFiles();
        }
    }

    private void Enqueue(in Entry entry)
    {
        if (_isBroken)
        {
            return;
        }

        List<Entry> batch;
        lock (_pendingGate)
        {
            _pending.Add(entry);
            if (_pending.Count < WriteBatchSize)
            {
                return;
            }

            batch = _pending;
            _pending = new List<Entry>(WriteBatchSize);
        }

        Write(batch);
    }

    private void Write(List<Entry> batch)
    {
        if (batch.Count == 0 || _isBroken)
        {
            return;
        }

        lock (_connectionGate)
        {
            try
            {
                using SqliteTransaction transaction = _connection.BeginTransaction();
                using SqliteCommand command = _connection.CreateCommand();
                command.Transaction = transaction;

                // 文件已变化时先移除旧行，避免残留其他算法的过期哈希；未变化时只补充新得到的列
                command.CommandText = $"""
                    DELETE FROM images WHERE path = $path AND (size <> $size OR mtime <> $mtime);
                    INSERT INTO images (path, size, mtime, width, height, format, exact, {_featureColumn}, taken)
                    VALUES ($path, $size, $mtime, $width, $height, $format, $exact, $feature, $taken)
                    ON CONFLICT (path) DO UPDATE SET
                        width = COALESCE(excluded.width, width),
                        height = COALESCE(excluded.height, height),
                        format = COALESCE(excluded.format, format),
                        exact = COALESCE(excluded.exact, exact),
                        {_featureColumn} = COALESCE(excluded.{_featureColumn}, {_featureColumn}),
                        taken = COALESCE(excluded.taken, taken);
                    """;
                SqliteParameter path = command.Parameters.Add("$path", SqliteType.Text);
                SqliteParameter size = command.Parameters.Add("$size", SqliteType.Integer);
                SqliteParameter mtime = command.Parameters.Add("$mtime", SqliteType.Integer);
                SqliteParameter width = command.Parameters.Add("$width", SqliteType.Integer);
                SqliteParameter height = command.Parameters.Add("$height", SqliteType.Integer);
                SqliteParameter format = command.Parameters.Add("$format", SqliteType.Text);
                SqliteParameter exact = command.Parameters.Add("$exact", SqliteType.Integer);
                SqliteParameter feature = command.Parameters.Add("$feature", _featureColumn == "dinov2" ? SqliteType.Blob : SqliteType.Integer);
                SqliteParameter taken = command.Parameters.Add("$taken", SqliteType.Integer);

                foreach (Entry entry in batch)
                {
                    path.Value = entry.Path;
                    size.Value = entry.SizeBytes;
                    mtime.Value = entry.LastWriteTicks;
                    width.Value = entry.Width ?? (object)DBNull.Value;
                    height.Value = entry.Height ?? (object)DBNull.Value;
                    format.Value = entry.FormatName ?? (object)DBNull.Value;
                    exact.Value = ToDbValue(entry.ExactHash);
                    feature.Value = entry.Feature is { Embedding: { } embedding }
                        ? ImageEmbedder.Pack(embedding)
                        : ToDbValue(entry.Feature?.Hash);
                    taken.Value = entry.Feature?.CaptureTime?.Ticks ?? (object)DBNull.Value;
                    command.ExecuteNonQuery();
                }

                transaction.Commit();
            }
            catch (Exception ex)
            {
                MarkBroken(ex);
            }
        }
    }

    private void MarkBroken(Exception ex)
    {
        _isBroken = true;
        _isCorrupt |= ex is SqliteException sqliteEx && HashCacheService.IsCorruption(sqliteEx);
    }

    private static ImageFeature? ReadFeature(SqliteDataReader reader)
    {
        const int FeatureColumn = 4;
        const int TakenColumn = 5;

        return reader.GetValue(FeatureColumn) switch
        {
            long hash => new ImageFeature(unchecked((ulong)hash)),
            byte[] { Length: ImageEmbedder.Dimensions } packed => new ImageFeature(
                0UL,
                ImageEmbedder.Unpack(packed),
                reader.IsDBNull(TakenColumn) ? null : new DateTime(reader.GetInt64(TakenColumn))),
            _ => null
        };
    }

    // SQLite 只有有符号 64 位整数，按位转换保存
    private static object ToDbValue(ulong? value)
        => value is { } v ? unchecked((long)v) : DBNull.Value;
}