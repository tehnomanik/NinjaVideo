using NinjaVideo.Audio;
using NinjaVideo.Core;
using NinjaVideo.Media;
using SkiaSharp;

namespace NinjaVideo.Compositing;

/// <summary>
/// Preview frame resolver managing ±10s ClipDecoder windows, still image decoding,
/// head->full proxy handoff, and mode-aware prefetching.
/// </summary>
public sealed class PreviewFrameResolver : IFrameResolver, IDisposable
{
    public const double DecoderWindowSeconds = 10.0;
    public const double PrefetchLookaheadSeconds = 0.5;

    private readonly GlobalFramePool _framePool;
    private readonly MediaCachePaths _cachePaths;
    private readonly Func<Guid, int> _generationProvider;

    private readonly object _lock = new();
    private readonly Dictionary<Guid, DecoderSlot> _decoders = new();
    private readonly Dictionary<string, SKBitmap> _imageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _imageLru = new();

    private sealed class DecoderSlot
    {
        public required ClipDecoder Decoder { get; init; }
        public double LastAccessedWallSec { get; set; }
        public double LastRequestedSourceSec { get; set; }
    }

    public PreviewFrameResolver(
        GlobalFramePool framePool,
        MediaCachePaths cachePaths,
        Func<Guid, int>? generationProvider = null)
    {
        _framePool = framePool;
        _cachePaths = cachePaths;
        _generationProvider = generationProvider ?? (_ => 0);
    }

    public GlobalFramePool FramePool => _framePool;

    public int ActiveDecoderCount
    {
        get { lock (_lock) return _decoders.Count; }
    }

    public ResolvedFrame ResolveVideoFrame(MediaAsset asset, TimeCode sourceTime, long snapshotVersion, bool allowStale)
    {
        if (asset.Kind == MediaKind.Image)
        {
            var img = GetOrLoadStillImage(asset.OriginalPath);
            return img is not null ? new ResolvedFrame(img) : default;
        }

        if (asset.Kind != MediaKind.Video || string.IsNullOrWhiteSpace(asset.Fingerprint))
            return default;

        double srcSec = Math.Max(0.0, sourceTime.Seconds);
        var slot = GetOrCreateDecoder(asset, srcSec);
        if (slot is null) return default;

        slot.LastRequestedSourceSec = srcSec;
        var buf = slot.Decoder.TryGetFrame(srcSec, allowStale, out bool isStale);
        if (buf is null || isStale)
        {
            slot.Decoder.Request(srcSec, snapshotVersion, isPrefetch: false);
        }

        return buf is not null ? new ResolvedFrame(buf, isStale) : default;
    }

    /// <summary>
    /// Maintains decoders within ±10s of playhead (+ next clip after cut) and schedules prefetch when Playing.
    /// </summary>
    public void UpdateWindowAndPrefetch(TimelineSnapshot snapshot, TimeCode playhead, PlaybackState state)
    {
        var doc = snapshot.Document;
        double t = playhead.Seconds;
        double w0 = Math.Max(0.0, t - DecoderWindowSeconds);
        double w1 = t + DecoderWindowSeconds;

        var keepAssets = new HashSet<Guid>();
        var assetById = new Dictionary<Guid, MediaAsset>(doc.Assets.Length);
        foreach (var a in doc.Assets)
            assetById[a.Id] = a;

        // Gather active/nearby video clips and next clip on each video track
        foreach (var track in doc.Tracks)
        {
            if (track.Kind != TrackKind.Video) continue;

            Clip? nextClipAfterPlayhead = null;
            foreach (var clip in doc.Clips)
            {
                if (clip.TrackId != track.Id) continue;
                if (!assetById.TryGetValue(clip.AssetId, out var asset) || asset.Kind != MediaKind.Video)
                    continue;

                double c0 = clip.TrackStart.Seconds;
                double c1 = clip.TrackEnd.Seconds;

                if (c1 >= w0 && c0 <= w1)
                {
                    keepAssets.Add(asset.Id);

                    if (state == PlaybackState.Playing && t >= c0 && t < c1)
                    {
                        double srcAtPlayhead = clip.SourceIn.Seconds + (t - c0);
                        double targetPrefetch = Math.Min(asset.Duration.Seconds, srcAtPlayhead + PrefetchLookaheadSeconds);
                        var slot = GetOrCreateDecoder(asset, srcAtPlayhead);
                        if (slot is not null)
                        {
                            slot.LastRequestedSourceSec = srcAtPlayhead;
                            slot.Decoder.Request(targetPrefetch, snapshot.Version, isPrefetch: true);
                        }
                    }
                }

                if (c0 > t && (nextClipAfterPlayhead is null || c0 < nextClipAfterPlayhead.TrackStart.Seconds))
                {
                    nextClipAfterPlayhead = clip;
                }
            }

            if (nextClipAfterPlayhead is not null && assetById.TryGetValue(nextClipAfterPlayhead.AssetId, out var nextAsset))
            {
                keepAssets.Add(nextAsset.Id);
                if (state == PlaybackState.Playing && nextClipAfterPlayhead.TrackStart.Seconds - t <= 4.0)
                {
                    var nextSlot = GetOrCreateDecoder(nextAsset, nextClipAfterPlayhead.SourceIn.Seconds);
                    nextSlot?.Decoder.Request(nextClipAfterPlayhead.SourceIn.Seconds, snapshot.Version, isPrefetch: true);
                }
            }
        }

        // Reap decoders outside the ±10s neighborhood
        List<ClipDecoder>? toDispose = null;
        lock (_lock)
        {
            foreach (var kv in _decoders)
            {
                if (!keepAssets.Contains(kv.Key))
                {
                    toDispose ??= new List<ClipDecoder>();
                    toDispose.Add(kv.Value.Decoder);
                }
            }
            if (toDispose is not null)
            {
                foreach (var d in toDispose)
                    _decoders.Remove(d.AssetId);
            }
        }

        if (toDispose is not null)
        {
            foreach (var d in toDispose)
                d.Dispose();
        }
    }

    private DecoderSlot? GetOrCreateDecoder(MediaAsset asset, double initialSourceSec)
    {
        lock (_lock)
        {
            if (_decoders.TryGetValue(asset.Id, out var existing))
            {
                existing.LastAccessedWallSec = Environment.TickCount64 / 1000.0;
                return existing;
            }
        }

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string fullProxy = _cachePaths.GetProxyPath(cacheId);
        string headProxy = _cachePaths.GetHeadProxyPath(cacheId);

        if (!File.Exists(fullProxy) && !File.Exists(headProxy))
            return null;

        DecoderSlot? created = null;
        var decoder = new ClipDecoder(
            asset.Id,
            _framePool,
            () =>
            {
                if (File.Exists(fullProxy)) return fullProxy;
                double src = created?.LastRequestedSourceSec ?? initialSourceSec;
                return src < 15.0 && File.Exists(headProxy) ? headProxy : null;
            },
            () => _generationProvider(asset.Id),
            asset.ColorMatrix);

        created = new DecoderSlot
        {
            Decoder = decoder,
            LastAccessedWallSec = Environment.TickCount64 / 1000.0,
            LastRequestedSourceSec = initialSourceSec
        };

        lock (_lock)
        {
            if (_decoders.TryGetValue(asset.Id, out var race))
            {
                decoder.Dispose();
                return race;
            }
            _decoders[asset.Id] = created;
            return created;
        }
    }

    private SKBitmap? GetOrLoadStillImage(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

        lock (_lock)
        {
            if (_imageCache.TryGetValue(path, out var cached))
                return cached;
        }

        SKBitmap? decoded;
        try
        {
            decoded = SKBitmap.Decode(path);
        }
        catch
        {
            decoded = null;
        }

        if (decoded is null) return null;

        lock (_lock)
        {
            if (_imageCache.TryGetValue(path, out var race))
            {
                decoded.Dispose();
                return race;
            }
            while (_imageLru.Count >= 32)
            {
                string victim = _imageLru[0];
                _imageLru.RemoveAt(0);
                if (_imageCache.Remove(victim, out var bmp))
                    bmp.Dispose();
            }
            _imageLru.Add(path);
            _imageCache[path] = decoded;
            return decoded;
        }
    }

    public void Dispose()
    {
        List<ClipDecoder> decoders;
        List<SKBitmap> images;
        lock (_lock)
        {
            decoders = _decoders.Values.Select(v => v.Decoder).ToList();
            _decoders.Clear();
            images = _imageCache.Values.ToList();
            _imageCache.Clear();
            _imageLru.Clear();
        }
        foreach (var d in decoders) d.Dispose();
        foreach (var img in images) img.Dispose();
    }
}
