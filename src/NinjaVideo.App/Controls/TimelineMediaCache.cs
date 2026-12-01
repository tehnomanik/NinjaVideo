using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using NinjaVideo.Core;
using NinjaVideo.Media;

namespace NinjaVideo.App.Controls;

/// <summary>
/// Asynchronous non-blocking cache for timeline filmstrip thumbnails and downsampled waveforms.
/// Never performs file I/O or JPEG decoding on the UI thread during Render().
/// Thumbnails are bounded by an LRU capacity with safe deferred disposal to avoid native leaks.
/// </summary>
public sealed class TimelineMediaCache : IDisposable
{
    public const int WaveformDisplayBucketsPerSec = 120;
    public const int DefaultMaxThumbnailEntries = 384;

    public sealed class CachedWaveform
    {
        public required int BucketsPerSec { get; init; }
        public required short[] Min { get; init; }
        public required short[] Max { get; init; }

        public (short Min, short Max) SampleRange(double startSec, double endSec)
        {
            if (Min.Length == 0) return (0, 0);
            int i0 = Math.Clamp((int)Math.Floor(startSec * BucketsPerSec), 0, Min.Length - 1);
            int i1 = Math.Clamp((int)Math.Ceiling(endSec * BucketsPerSec), i0 + 1, Min.Length);
            short lo = short.MaxValue;
            short hi = short.MinValue;
            for (int i = i0; i < i1; i++)
            {
                if (Min[i] < lo) lo = Min[i];
                if (Max[i] > hi) hi = Max[i];
            }
            return lo <= hi ? (lo, hi) : ((short)0, (short)0);
        }
    }

    private sealed class ThumbEntry
    {
        public required string Key { get; init; }
        public required Bitmap Bitmap { get; init; }
    }

    private readonly MediaCachePaths _cachePaths;
    private readonly int _maxThumbnails;
    private readonly Action<Action> _disposeDispatcher;

    private readonly object _thumbLock = new();
    private readonly Dictionary<string, LinkedListNode<ThumbEntry>> _thumbMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<ThumbEntry> _thumbLru = new();

    private readonly ConcurrentDictionary<string, byte> _thumbInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedWaveform?> _waveforms = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _waveInFlight = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public TimelineMediaCache(
        MediaCachePaths cachePaths,
        int maxThumbnails = DefaultMaxThumbnailEntries,
        Action<Action>? disposeDispatcher = null)
    {
        _cachePaths = cachePaths;
        _maxThumbnails = Math.Max(8, maxThumbnails);
        _disposeDispatcher = disposeDispatcher
            ?? (action => Dispatcher.UIThread.Post(action, DispatcherPriority.Background));
    }

    public int MaxThumbnails => _maxThumbnails;

    public int CachedThumbnailCount
    {
        get { lock (_thumbLock) return _thumbMap.Count; }
    }

    public event Action? AssetVisualReady;

    public Bitmap? TryGetThumb(MediaAsset asset, int oneBasedIndex)
    {
        if (asset.Kind == MediaKind.Image)
        {
            string imgKey = "img:" + asset.OriginalPath;
            if (TryGetCachedBitmap(imgKey, out var imgBmp))
                return imgBmp;

            if (_thumbInFlight.TryAdd(imgKey, 1))
            {
                _ = Task.Run(() => LoadBitmapAsync(imgKey, asset.OriginalPath));
            }
            return null;
        }

        if (string.IsNullOrWhiteSpace(asset.Fingerprint)) return null;
        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string key = $"{cacheId}:{oneBasedIndex}";
        if (TryGetCachedBitmap(key, out var bmp))
            return bmp;

        string path = _cachePaths.GetThumbPath(cacheId, oneBasedIndex);
        if (!File.Exists(path))
        {
            if (oneBasedIndex > 1 && TryGetCachedBitmap($"{cacheId}:1", out var firstBmp))
                return firstBmp;
            return null;
        }

        if (_thumbInFlight.TryAdd(key, 1))
        {
            _ = Task.Run(() => LoadBitmapAsync(key, path));
        }

        if (oneBasedIndex > 1 && TryGetCachedBitmap($"{cacheId}:1", out var fallback))
            return fallback;
        return null;
    }

    public CachedWaveform? TryGetWaveform(MediaAsset asset)
    {
        if (!asset.HasAudio || string.IsNullOrWhiteSpace(asset.Fingerprint))
            return null;

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        if (_waveforms.TryGetValue(cacheId, out var wf))
            return wf;

        string wavePath = _cachePaths.GetWaveformPath(cacheId);
        if (!File.Exists(wavePath))
            return null;

        if (_waveInFlight.TryAdd(cacheId, 1))
        {
            _ = Task.Run(() => LoadWaveformAsync(cacheId, wavePath));
        }
        return null;
    }

    public void InvalidateAsset(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) return;
        string cacheId = AssetFingerprint.GetCacheId(fingerprint);
        string prefix = cacheId + ":";

        List<Bitmap>? evicted = null;
        lock (_thumbLock)
        {
            var node = _thumbLru.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    _thumbLru.Remove(node);
                    _thumbMap.Remove(node.Value.Key);
                    evicted ??= new List<Bitmap>();
                    evicted.Add(node.Value.Bitmap);
                }
                node = next;
            }
        }

        ScheduleDispose(evicted);
        _waveforms.TryRemove(cacheId, out _);
    }

    internal void InsertThumbnailForTest(string key, Bitmap bitmap)
    {
        InsertCachedBitmap(key, bitmap);
    }

    private bool TryGetCachedBitmap(string key, out Bitmap? bitmap)
    {
        lock (_thumbLock)
        {
            if (_disposed || !_thumbMap.TryGetValue(key, out var node))
            {
                bitmap = null;
                return false;
            }

            _thumbLru.Remove(node);
            _thumbLru.AddLast(node);
            bitmap = node.Value.Bitmap;
            return true;
        }
    }

    private void InsertCachedBitmap(string key, Bitmap bitmap)
    {
        List<Bitmap>? evicted = null;
        lock (_thumbLock)
        {
            if (_disposed)
            {
                evicted = [bitmap];
            }
            else
            {
                if (_thumbMap.TryGetValue(key, out var existing))
                {
                    _thumbLru.Remove(existing);
                    _thumbMap.Remove(key);
                    evicted ??= new List<Bitmap>();
                    evicted.Add(existing.Value.Bitmap);
                }

                var node = new LinkedListNode<ThumbEntry>(new ThumbEntry { Key = key, Bitmap = bitmap });
                _thumbLru.AddLast(node);
                _thumbMap[key] = node;

                while (_thumbMap.Count > _maxThumbnails && _thumbLru.First is { } oldest)
                {
                    _thumbLru.RemoveFirst();
                    _thumbMap.Remove(oldest.Value.Key);
                    evicted ??= new List<Bitmap>();
                    evicted.Add(oldest.Value.Bitmap);
                }
            }
        }

        ScheduleDispose(evicted);
    }

    private void ScheduleDispose(List<Bitmap>? bitmaps)
    {
        if (bitmaps is null || bitmaps.Count == 0) return;
        _disposeDispatcher(() =>
        {
            foreach (var bmp in bitmaps)
            {
                try { bmp.Dispose(); } catch { }
            }
        });
    }

    private void LoadBitmapAsync(string key, string path)
    {
        try
        {
            if (_disposed || !File.Exists(path)) return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bmp = Bitmap.DecodeToWidth(fs, 160);
            InsertCachedBitmap(key, bmp);
            AssetVisualReady?.Invoke();
        }
        catch
        {
        }
        finally
        {
            _thumbInFlight.TryRemove(key, out _);
        }
    }

    private void LoadWaveformAsync(string cacheId, string wavePath)
    {
        try
        {
            if (_disposed) return;
            using var reader = WaveformReader.Open(wavePath);
            var (mins, maxs) = reader.ReadDownsampled(WaveformDisplayBucketsPerSec);
            _waveforms[cacheId] = new CachedWaveform
            {
                BucketsPerSec = WaveformDisplayBucketsPerSec,
                Min = mins,
                Max = maxs
            };
            AssetVisualReady?.Invoke();
        }
        catch
        {
        }
        finally
        {
            _waveInFlight.TryRemove(cacheId, out _);
        }
    }

    public void Dispose()
    {
        List<Bitmap> toDispose;
        lock (_thumbLock)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = new List<Bitmap>(_thumbMap.Count);
            foreach (var node in _thumbLru)
                toDispose.Add(node.Bitmap);
            _thumbLru.Clear();
            _thumbMap.Clear();
        }

        _waveforms.Clear();
        ScheduleDispose(toDispose);
    }
}
