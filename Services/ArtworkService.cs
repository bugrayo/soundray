using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace SoundRay.Services;

/// <summary>
/// Albüm kapaklarını indirir, sınırlı LRU bellek önbelleğinde ve disk (%LocalAppData%\SoundRay\artcache) önbelleğinde tutar.
/// </summary>
public class ArtworkService
{
    public const long DefaultMaxCacheBytes = 96L * 1024 * 1024;
    public const int DefaultMaxCacheEntries = 200;
    public const long DefaultMaxDiskCacheBytes = 200L * 1024 * 1024;

    private const int MinDecodeWidth = 64;
    private const int MaxDecodeWidth = 1024;
    private const int DownloadBufferSize = 80 * 1024;
    private const int FileBufferSize = 64 * 1024;
    private const long MaxDownloadBytes = 20L * 1024 * 1024;
    private const int PruneEveryNDownloads = 20;
    private const long FailureCooldownMs = 60_000;
    private const int MaxFailedEntries = 256;

    private sealed class CacheEntry(string key, BitmapImage image, long estimatedBytes)
    {
        public string Key { get; } = key;
        public BitmapImage Image { get; } = image;
        public long EstimatedBytes { get; } = estimatedBytes;
    }

    private readonly long _maxCacheBytes;
    private readonly int _maxCacheEntries;
    private readonly long _maxDiskCacheBytes;

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _memoryMap = new();
    private readonly LinkedList<CacheEntry> _lruList = new();
    private long _currentCacheBytes;

    private readonly ConcurrentDictionary<string, Lazy<Task<BitmapImage?>>> _inflight = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _diskDownloads = new();
    private readonly ConcurrentDictionary<string, long> _failedUntil = new();
    private readonly SemaphoreSlim _gate = new(6, 6);

    private int _downloadsSincePrune;
    private int _isPruning;

    public ArtworkService(
        long maxCacheBytes = DefaultMaxCacheBytes,
        int maxCacheEntries = DefaultMaxCacheEntries,
        long maxDiskCacheBytes = DefaultMaxDiskCacheBytes)
    {
        _maxCacheBytes = Math.Max(0, maxCacheBytes);
        _maxCacheEntries = Math.Max(0, maxCacheEntries);
        _maxDiskCacheBytes = Math.Max(0, maxDiskCacheBytes);
    }

    public long CurrentCacheBytes => Interlocked.Read(ref _currentCacheBytes);

    public async Task<BitmapImage?> GetAsync(string? key, int decodeWidth = 256)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        var clampedWidth = Math.Clamp(decodeWidth, MinDecodeWidth, MaxDecodeWidth);
        var cacheKey = $"{key}|{clampedWidth}";

        var cached = TryGetFromMemory(cacheKey);
        if (cached is not null)
            return cached;

        if (IsTemporarilyFailed(cacheKey))
            return null;

        var lazy = _inflight.GetOrAdd(
            cacheKey,
            _ => new Lazy<Task<BitmapImage?>>(
                () => Task.Run(() => LoadAndCacheAsync(key, cacheKey, clampedWidth)),
                LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
        finally
        {
            _inflight.TryRemove(KeyValuePair.Create(cacheKey, lazy));
        }
    }

    public Task PruneCacheAsync()
    {
        if (Interlocked.CompareExchange(ref _isPruning, 1, 0) != 0)
            return Task.CompletedTask;

        return Task.Run(() =>
        {
            try
            {
                var dir = new DirectoryInfo(AppPaths.ArtCacheDir);
                if (!dir.Exists)
                    return;

                var entries = new List<(string Path, long Length, DateTime LastUsedUtc)>();
                long totalBytes = 0;
                var staleTmpCutoff = DateTime.UtcNow.AddHours(-1);

                foreach (var file in dir.EnumerateFiles())
                {
                    try
                    {
                        if (file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                        {
                            if (file.LastWriteTimeUtc < staleTmpCutoff)
                                file.Delete();
                            continue;
                        }

                        var length = file.Length;
                        var lastAccess = file.LastAccessTimeUtc;
                        var lastWrite = file.LastWriteTimeUtc;
                        var lastUsed = lastAccess > lastWrite ? lastAccess : lastWrite;
                        entries.Add((file.FullName, length, lastUsed));
                        totalBytes += length;
                    }
                    catch
                    {
                        // Kilitli veya erişilemeyen dosyaları atla.
                    }
                }

                if (totalBytes <= _maxDiskCacheBytes)
                    return;

                // Sınır aşıldığında %90 seviyesine indirerek her indirmede yeniden temizlik yapılmasını önle.
                var targetBytes = _maxDiskCacheBytes * 9 / 10;
                entries.Sort(static (a, b) => a.LastUsedUtc.CompareTo(b.LastUsedUtc));

                foreach (var entry in entries)
                {
                    if (totalBytes <= targetBytes)
                        break;

                    try
                    {
                        File.Delete(entry.Path);
                        totalBytes -= entry.Length;
                    }
                    catch
                    {
                        // Kilitli veya silinemeyen dosyaları yut.
                    }
                }
            }
            catch
            {
                // Önbellek temizliği uygulamayı etkilememeli.
            }
            finally
            {
                Interlocked.Exchange(ref _isPruning, 0);
            }
        });
    }

    private async Task<BitmapImage?> LoadAndCacheAsync(string key, string cacheKey, int decodeWidth)
    {
        var cached = TryGetFromMemory(cacheKey);
        if (cached is not null)
            return cached;

        var isRemote = false;
        BitmapImage? image = null;

        try
        {
            if (key.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                var path = ResolveLocalPath(key);
                if (string.IsNullOrWhiteSpace(path))
                    return null;

                image = await DecodeFromFileAsync(path, decodeWidth, deleteIfCorrupt: false, touchTimestamp: false)
                    .ConfigureAwait(false);
            }
            else if (Uri.TryCreate(key, UriKind.Absolute, out var uri) &&
                     (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                isRemote = true;
                var hash = ComputeKeyHash(key);
                var cachePath = Path.Combine(AppPaths.ArtCacheDir, hash + ".img");

                var hasFile = await EnsureDownloadedAsync(uri, hash, cachePath).ConfigureAwait(false);
                if (hasFile)
                {
                    image = await DecodeFromFileAsync(cachePath, decodeWidth, deleteIfCorrupt: true, touchTimestamp: true)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                return null;
            }
        }
        catch
        {
            image = null;
        }

        if (image is not null)
        {
            _failedUntil.TryRemove(cacheKey, out _);
            SetMemoryCache(cacheKey, image, decodeWidth);
        }
        else if (isRemote)
        {
            MarkFailed(cacheKey);
        }

        return image;
    }

    private async Task<bool> EnsureDownloadedAsync(Uri uri, string hash, string cachePath)
    {
        if (HasUsableCacheFile(cachePath))
            return true;

        // Farklı decodeWidth değerleri aynı URL'i eşzamanlı isterse HTTP indirmesi tek kez yapılır.
        var lazy = _diskDownloads.GetOrAdd(
            hash,
            _ => new Lazy<Task<bool>>(
                () => DownloadToDiskAsync(uri, hash, cachePath),
                LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
        finally
        {
            _diskDownloads.TryRemove(KeyValuePair.Create(hash, lazy));
        }
    }

    private async Task<bool> DownloadToDiskAsync(Uri uri, string hash, string cachePath)
    {
        if (HasUsableCacheFile(cachePath))
            return true;

        await _gate.WaitAsync().ConfigureAwait(false);
        string? tempPath = null;
        var moved = false;
        try
        {
            if (HasUsableCacheFile(cachePath))
                return true;

            Directory.CreateDirectory(AppPaths.ArtCacheDir);

            using var response = await SoundRayHttp.Client
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return false;

            if (response.Content.Headers.ContentLength is 0 or > MaxDownloadBytes)
                return false;

            tempPath = Path.Combine(AppPaths.ArtCacheDir, $"{hash}.{Guid.NewGuid():N}.tmp");

            var networkStream = await response.Content
                .ReadAsStreamAsync()
                .ConfigureAwait(false);

            long totalBytes = 0;
            await using (networkStream.ConfigureAwait(false))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(DownloadBufferSize);
                try
                {
                    var fileStream = new FileStream(
                        tempPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        DownloadBufferSize,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);

                    await using (fileStream.ConfigureAwait(false))
                    {
                        while (true)
                        {
                            var read = await networkStream
                                .ReadAsync(buffer.AsMemory(0, DownloadBufferSize))
                                .ConfigureAwait(false);

                            if (read == 0)
                                break;

                            totalBytes += read;
                            if (totalBytes > MaxDownloadBytes)
                                return false;

                            await fileStream
                                .WriteAsync(buffer.AsMemory(0, read))
                                .ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            if (totalBytes == 0)
                return false;

            try
            {
                File.Move(tempPath, cachePath, overwrite: true);
                moved = true;
            }
            catch (IOException)
            {
                return HasUsableCacheFile(cachePath);
            }

            if (Interlocked.Increment(ref _downloadsSincePrune) >= PruneEveryNDownloads)
            {
                Interlocked.Exchange(ref _downloadsSincePrune, 0);
                _ = PruneCacheAsync();
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _gate.Release();
            if (!moved && tempPath is not null)
                TryDeleteFile(tempPath);
        }
    }

    private static async Task<BitmapImage?> DecodeFromFileAsync(
        string path,
        int decodeWidth,
        bool deleteIfCorrupt,
        bool touchTimestamp)
    {
        BitmapImage? image = null;
        var shouldDelete = false;

        try
        {
            var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            await using (fs.ConfigureAwait(false))
            {
                if (fs.Length > 0)
                    image = CreateFromStream(fs, decodeWidth);

                if (image is null)
                    shouldDelete = deleteIfCorrupt;
            }
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch
        {
            return null;
        }

        if (shouldDelete)
        {
            TryDeleteFile(path);
        }
        else if (image is not null && touchTimestamp)
        {
            TryTouchCacheFile(path);
        }

        return image;
    }

    private static BitmapImage? CreateFromStream(Stream stream, int decodeWidth)
    {
        try
        {
            if (stream.CanSeek && stream.Length == 0)
                return null;

            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            img.DecodePixelWidth = decodeWidth;
            img.StreamSource = stream;
            img.EndInit();

            if (img.PixelWidth <= 0 || img.PixelHeight <= 0)
                return null;

            img.Freeze();
            return img;
        }
        catch
        {
            return null;
        }
    }

    private BitmapImage? TryGetFromMemory(string cacheKey)
    {
        lock (_cacheLock)
        {
            if (!_memoryMap.TryGetValue(cacheKey, out var node))
                return null;

            if (!ReferenceEquals(_lruList.First, node))
            {
                _lruList.Remove(node);
                _lruList.AddFirst(node);
            }

            return node.Value.Image;
        }
    }

    private void SetMemoryCache(string cacheKey, BitmapImage image, int decodeWidth)
    {
        if (_maxCacheBytes <= 0 || _maxCacheEntries <= 0)
            return;

        var estimatedBytes = (long)decodeWidth * decodeWidth * 4L;
        lock (_cacheLock)
        {
            if (_memoryMap.TryGetValue(cacheKey, out var existing))
            {
                _lruList.Remove(existing);
                _memoryMap.Remove(cacheKey);
                Interlocked.Add(ref _currentCacheBytes, -existing.Value.EstimatedBytes);
            }

            var node = _lruList.AddFirst(new CacheEntry(cacheKey, image, estimatedBytes));
            _memoryMap[cacheKey] = node;
            Interlocked.Add(ref _currentCacheBytes, estimatedBytes);

            while (_lruList.Last is { } tail &&
                   (_memoryMap.Count > _maxCacheEntries || Interlocked.Read(ref _currentCacheBytes) > _maxCacheBytes))
            {
                _lruList.RemoveLast();
                _memoryMap.Remove(tail.Value.Key);
                Interlocked.Add(ref _currentCacheBytes, -tail.Value.EstimatedBytes);
            }
        }
    }

    private bool IsTemporarilyFailed(string cacheKey)
    {
        if (!_failedUntil.TryGetValue(cacheKey, out var untilTick))
            return false;

        if (Environment.TickCount64 < untilTick)
            return true;

        _failedUntil.TryRemove(KeyValuePair.Create(cacheKey, untilTick));
        return false;
    }

    private void MarkFailed(string cacheKey)
    {
        var now = Environment.TickCount64;
        if (_failedUntil.Count >= MaxFailedEntries)
        {
            foreach (var kv in _failedUntil)
            {
                if (now >= kv.Value)
                    _failedUntil.TryRemove(kv);
            }

            if (_failedUntil.Count >= MaxFailedEntries)
                _failedUntil.Clear();
        }

        _failedUntil[cacheKey] = now + FailureCooldownMs;
    }

    private static string ComputeKeyHash(string key)
    {
        Span<byte> hash = stackalloc byte[SHA1.HashSizeInBytes];
        var byteCount = Encoding.UTF8.GetByteCount(key);
        if (byteCount <= 512)
        {
            Span<byte> utf8 = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(key, utf8);
            SHA1.HashData(utf8, hash);
        }
        else
        {
            SHA1.HashData(Encoding.UTF8.GetBytes(key), hash);
        }

        // Mevcut disk önbelleğiyle uyumluluk için SHA1'in ilk 24 hex karakteri (12 bayt).
        return Convert.ToHexStringLower(hash[..12]);
    }

    private static string? ResolveLocalPath(string key)
    {
        var raw = key[5..];
        if (raw.StartsWith("//", StringComparison.Ordinal) &&
            Uri.TryCreate(key, UriKind.Absolute, out var fileUri) &&
            fileUri.IsFile)
        {
            return fileUri.LocalPath;
        }

        return raw;
    }

    private static bool HasUsableCacheFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryTouchCacheFile(string path)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now - File.GetLastWriteTimeUtc(path) > TimeSpan.FromHours(12))
                File.SetLastWriteTimeUtc(path, now);
        }
        catch
        {
            // Kilitli veya silinmiş dosya olabilir.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Kilitli veya silinmiş dosya olabilir.
        }
    }
}
