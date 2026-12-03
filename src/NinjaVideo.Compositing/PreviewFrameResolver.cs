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
    public const double PrefetchLookaheadSeconds = 0.75;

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
        => ResolveVideoFrame(asset, sourceTime, snapshotVersion, allowStale, asset.Id);

    public ResolvedFrame ResolveVideoFrame(MediaAsset asset, TimeCode sourceTime, long snapshotVersion, bool allowStale, Guid streamKey)
    {
        if (asset.Kind == MediaKind.Image)
        {
            var img = GetOrLoadStillImage(asset.OriginalPath);
            return img is not null ? new ResolvedFrame(img) : default;
        }

        if (asset.Kind != MediaKind.Video || string.IsNullOrWhiteSpace(asset.Fingerprint))
            return default;

        double srcSec = Math.Max(0.0, sourceTime.Seconds);
        Guid key = streamKey == Guid.Empty ? asset.Id : streamKey;
        var slot = GetOrCreateDecoder(key, asset, srcSec);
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
    /// Maintains decoders per active clip within ±10s of playhead (+ transition partners) and schedules forward prefetch when Playing.
    /// </summary>
    public void UpdateWindowAndPrefetch(TimelineSnapshot snapshot, TimeCode playhead, PlaybackState state)
    {
        var doc = snapshot.Document;
        double t = playhead.Seconds;
        double w0 = Math.Max(0.0, t - DecoderWindowSeconds);
        double w1 = t + DecoderWindowSeconds;

        var keepStreams = new HashSet<Guid>();
        var assetById = new Dictionary<Guid, MediaAsset>(doc.Assets.Length);
        foreach (var a in doc.Assets)
            assetById[a.Id] = a;

        Dictionary<Guid, double>? transitionEntryByRightClipId = null;
        if (!doc.Transitions.IsDefaultOrEmpty)
        {
            var clipById = new Dictionary<Guid, Clip>(doc.Clips.Length);
            foreach (var c in doc.Clips)
                clipById[c.Id] = c;

            foreach (var tr in doc.Transitions)
            {
                if (!clipById.TryGetValue(tr.LeftClipId, out var left) ||
                    !clipById.TryGetValue(tr.RightClipId, out var right))
                {
                    continue;
                }

                double cutSec = left.TrackEnd.Seconds;
                double half = tr.Duration.Seconds * 0.5;
                double tw0 = cutSec - half;
                double tw1 = cutSec + half;

                if (tw1 >= w0 && tw0 <= w1)
                {
                    if (assetById.TryGetValue(left.AssetId, out var lAsset) && lAsset.Kind == MediaKind.Video)
                    {
                        keepStreams.Add(left.Id);
                        if (state == PlaybackState.Playing && t >= tw0 - 2.0 && t < tw1)
                            PrefetchClipAt(left.Id, lAsset, left, t, snapshot.Version);
                    }

                    if (assetById.TryGetValue(right.AssetId, out var rAsset) && rAsset.Kind == MediaKind.Video)
                    {
                        keepStreams.Add(right.Id);
                        double rSpeed = right.EffectiveSpeed;
                        double entrySrc = Math.Clamp(right.SourceIn.Seconds - half * rSpeed, 0.0, rAsset.Duration.Seconds);
                        transitionEntryByRightClipId ??= new Dictionary<Guid, double>();
                        transitionEntryByRightClipId[right.Id] = entrySrc;

                        if (state == PlaybackState.Playing && t >= tw0 - 2.0 && t < tw1)
                        {
                            double rawSrc = right.SourceIn.Seconds + (t - right.TrackStart.Seconds) * rSpeed;
                            double lookahead = Math.Clamp(PrefetchLookaheadSeconds * Math.Max(1.0, rSpeed), PrefetchLookaheadSeconds, 3.0);
                            double targetSrc = t < tw0
                                ? entrySrc
                                : Math.Clamp(rawSrc + lookahead, entrySrc, rAsset.Duration.Seconds);
                            var slot = GetOrCreateDecoder(right.Id, rAsset, Math.Clamp(rawSrc, entrySrc, rAsset.Duration.Seconds));
                            if (slot is not null)
                            {
                                slot.LastRequestedSourceSec = Math.Clamp(rawSrc, 0.0, rAsset.Duration.Seconds);
                                slot.Decoder.Request(targetSrc, snapshot.Version, isPrefetch: true);
                            }
                        }
                    }
                }
            }
        }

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
                    keepStreams.Add(clip.Id);

                    if (state == PlaybackState.Playing && t >= c0 && t < c1)
                    {
                        PrefetchClipAt(clip.Id, asset, clip, t, snapshot.Version);
                    }
                }

                if (c0 > t && (nextClipAfterPlayhead is null || c0 < nextClipAfterPlayhead.TrackStart.Seconds))
                {
                    nextClipAfterPlayhead = clip;
                }
            }

            if (nextClipAfterPlayhead is not null && assetById.TryGetValue(nextClipAfterPlayhead.AssetId, out var nextAsset))
            {
                keepStreams.Add(nextClipAfterPlayhead.Id);
                if (state == PlaybackState.Playing && nextClipAfterPlayhead.TrackStart.Seconds - t <= 4.0)
                {
                    double warmSrc = transitionEntryByRightClipId is not null &&
                                     transitionEntryByRightClipId.TryGetValue(nextClipAfterPlayhead.Id, out var entrySrc)
                        ? entrySrc
                        : nextClipAfterPlayhead.SourceIn.Seconds;
                    var nextSlot = GetOrCreateDecoder(nextClipAfterPlayhead.Id, nextAsset, warmSrc);
                    nextSlot?.Decoder.Request(warmSrc, snapshot.Version, isPrefetch: true);
                }
            }
        }

        // Reap decoders outside the ±10s neighborhood
        List<(Guid Key, ClipDecoder Decoder)>? toDispose = null;
        lock (_lock)
        {
            foreach (var kv in _decoders)
            {
                if (!keepStreams.Contains(kv.Key))
                {
                    toDispose ??= new List<(Guid, ClipDecoder)>();
                    toDispose.Add((kv.Key, kv.Value.Decoder));
                }
            }
            if (toDispose is not null)
            {
                foreach (var item in toDispose)
                    _decoders.Remove(item.Key);
            }
        }

        if (toDispose is not null)
        {
            foreach (var item in toDispose)
                item.Decoder.Dispose();
        }
    }

    private void PrefetchClipAt(Guid streamKey, MediaAsset asset, Clip clip, double timelineSec, long snapshotVersion)
    {
        double speed = clip.EffectiveSpeed;
        double rawSrc = clip.SourceIn.Seconds + (timelineSec - clip.TrackStart.Seconds) * speed;
        double clampedSrc = Math.Clamp(rawSrc, 0.0, asset.Duration.Seconds);
        double lookahead = Math.Clamp(PrefetchLookaheadSeconds * Math.Max(1.0, speed), PrefetchLookaheadSeconds, 3.0);
        double targetPrefetch = Math.Clamp(rawSrc + lookahead, 0.0, asset.Duration.Seconds);

        var slot = GetOrCreateDecoder(streamKey, asset, clampedSrc);
        if (slot is not null)
        {
            slot.LastRequestedSourceSec = clampedSrc;
            slot.Decoder.Request(targetPrefetch, snapshotVersion, isPrefetch: true);
        }
    }

    private DecoderSlot? GetOrCreateDecoder(Guid streamKey, MediaAsset asset, double initialSourceSec)
    {
        lock (_lock)
        {
            if (_decoders.TryGetValue(streamKey, out var existing))
            {
                existing.LastAccessedWallSec = Environment.TickCount64 / 1000.0;
                return existing;
            }
        }

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string fullProxy = _cachePaths.GetProxyPath(cacheId);
        string headProxy = _cachePaths.GetHeadProxyPath(cacheId);

        bool hasOriginal = !string.IsNullOrWhiteSpace(asset.OriginalPath) && File.Exists(asset.OriginalPath);
        if (!File.Exists(fullProxy) && !File.Exists(headProxy) && !hasOriginal)
            return null;

        DecoderSlot? created = null;
        var decoder = new ClipDecoder(
            asset.Id,
            _framePool,
            () =>
            {
                if (File.Exists(fullProxy)) return (fullProxy, false);
                double src = created?.LastRequestedSourceSec ?? initialSourceSec;
                if (src < 15.0 && File.Exists(headProxy)) return (headProxy, false);
                return File.Exists(asset.OriginalPath) ? (asset.OriginalPath, true) : (null, false);
            },
            () => _generationProvider(asset.Id),
            asset.ColorMatrix,
            directRotationDegrees: asset.RotationDegrees);

        created = new DecoderSlot
        {
            Decoder = decoder,
            LastAccessedWallSec = Environment.TickCount64 / 1000.0,
            LastRequestedSourceSec = initialSourceSec
        };

        lock (_lock)
        {
            if (_decoders.TryGetValue(streamKey, out var race))
            {
                decoder.Dispose();
                return race;
            }
            _decoders[streamKey] = created;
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

    public void ReleaseAsset(Guid assetId, string? originalPath = null)
    {
        List<ClipDecoder>? toDispose = null;
        SKBitmap? imageToDispose = null;

        lock (_lock)
        {
            List<Guid>? removeKeys = null;
            foreach (var kv in _decoders)
            {
                if (kv.Value.Decoder.AssetId == assetId)
                {
                    removeKeys ??= new List<Guid>();
                    removeKeys.Add(kv.Key);
                    toDispose ??= new List<ClipDecoder>();
                    toDispose.Add(kv.Value.Decoder);
                }
            }
            if (removeKeys is not null)
            {
                foreach (var k in removeKeys)
                    _decoders.Remove(k);
            }

            if (!string.IsNullOrWhiteSpace(originalPath) && _imageCache.Remove(originalPath, out var bmp))
            {
                _imageLru.Remove(originalPath);
                imageToDispose = bmp;
            }
        }

        if (toDispose is not null)
        {
            foreach (var d in toDispose)
                d.Dispose();
        }
        imageToDispose?.Dispose();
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
