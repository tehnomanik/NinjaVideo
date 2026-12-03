using NinjaVideo.Core;
using NinjaVideo.Media;

namespace NinjaVideo.Audio;

public sealed class PeakMeterState
{
    private float _left;
    private float _right;

    public float Left => Volatile.Read(ref _left);
    public float Right => Volatile.Read(ref _right);

    internal void Update(float left, float right)
    {
        Volatile.Write(ref _left, left);
        Volatile.Write(ref _right, right);
    }
}

/// <summary>
/// Thread-safe LRU cache of open memory-mapped AudioWaveReader instances.
/// Opened on the feeder/offline thread (never the RT callback).
/// </summary>
public sealed class AudioReaderCache : IDisposable
{
    private readonly MediaCachePaths _cachePaths;
    private readonly int _maxOpenReaders;
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly Dictionary<string, (AudioWaveReader Reader, double StartOffsetSeconds)> _overrides = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (AudioWaveReader Reader, double StartOffsetSeconds)> _clipOverrides = new();

    private sealed record CacheEntry(string Fingerprint, string CacheId, AudioWaveReader? Reader);

    public AudioReaderCache(MediaCachePaths? cachePaths = null, int maxOpenReaders = 64)
    {
        _cachePaths = cachePaths ?? new MediaCachePaths();
        _maxOpenReaders = Math.Max(4, maxOpenReaders);
    }

    public void RegisterOverride(string fingerprint, AudioWaveReader reader, double startOffsetSeconds = 0.0)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) return;
        lock (_lock)
        {
            _overrides[fingerprint] = (reader, Math.Max(0.0, startOffsetSeconds));
        }
    }

    public void RegisterClipOverride(Guid clipId, AudioWaveReader reader, double startOffsetSeconds = 0.0)
    {
        if (clipId == Guid.Empty) return;
        lock (_lock)
        {
            _clipOverrides[clipId] = (reader, Math.Max(0.0, startOffsetSeconds));
        }
    }

    public AudioWaveReader? GetOrOpenWithOffset(MediaAsset asset, out double startOffsetSeconds)
    {
        startOffsetSeconds = 0.0;
        if (!asset.HasAudio || asset.Kind == MediaKind.Image || string.IsNullOrWhiteSpace(asset.Fingerprint))
            return null;

        lock (_lock)
        {
            if (_overrides.TryGetValue(asset.Fingerprint, out var ov))
            {
                startOffsetSeconds = ov.StartOffsetSeconds;
                return ov.Reader;
            }
        }
        return GetOrOpen(asset);
    }

    public AudioWaveReader? GetOrOpenForClip(Clip clip, MediaAsset asset, out double startOffsetSeconds, out bool isPreRetimed)
    {
        startOffsetSeconds = 0.0;
        isPreRetimed = false;
        if (!asset.HasAudio || asset.Kind == MediaKind.Image || string.IsNullOrWhiteSpace(asset.Fingerprint))
            return null;

        lock (_lock)
        {
            if (_clipOverrides.TryGetValue(clip.Id, out var clipOv))
            {
                startOffsetSeconds = clipOv.StartOffsetSeconds;
                isPreRetimed = true;
                return clipOv.Reader;
            }
            if (_overrides.TryGetValue(asset.Fingerprint, out var ov))
            {
                startOffsetSeconds = ov.StartOffsetSeconds;
                return ov.Reader;
            }
        }
        return GetOrOpen(asset);
    }

    public AudioWaveReader? GetOrOpen(MediaAsset asset)
    {
        if (!asset.HasAudio || asset.Kind == MediaKind.Image || string.IsNullOrWhiteSpace(asset.Fingerprint))
            return null;

        string fp = asset.Fingerprint;

        lock (_lock)
        {
            if (_map.TryGetValue(fp, out var existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                if (existing.Value.Reader is not null)
                    return existing.Value.Reader;

                // Retry opening if WAV appeared since last negative check
                string pathRetry = _cachePaths.GetAudioCachePath(existing.Value.CacheId);
                if (!File.Exists(pathRetry)) return null;
                _lru.Remove(existing);
                _map.Remove(fp);
            }
        }

        string cacheId = AssetFingerprint.GetCacheId(fp);
        string wavPath = _cachePaths.GetAudioCachePath(cacheId);
        AudioWaveReader? opened = null;
        if (File.Exists(wavPath))
        {
            try { opened = AudioWaveReader.Open(wavPath); }
            catch { opened = null; }
        }

        lock (_lock)
        {
            if (_map.TryGetValue(fp, out var race))
            {
                opened?.Dispose();
                return race.Value.Reader;
            }

            if (_map.Count >= _maxOpenReaders && _lru.Last is not null)
            {
                var victim = _lru.Last;
                _lru.RemoveLast();
                _map.Remove(victim.Value.Fingerprint);
                victim.Value.Reader?.Dispose();
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(fp, cacheId, opened));
            _lru.AddFirst(node);
            _map[fp] = node;
            return opened;
        }
    }

    public void InvalidateAsset(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) return;

        AudioWaveReader? toDispose = null;
        lock (_lock)
        {
            if (_map.TryGetValue(fingerprint, out var node))
            {
                _lru.Remove(node);
                _map.Remove(fingerprint);
                toDispose = node.Value.Reader;
            }
        }
        toDispose?.Dispose();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var entry in _lru)
                entry.Reader?.Dispose();
            _lru.Clear();
            _map.Clear();
            foreach (var ov in _overrides.Values)
                ov.Reader.Dispose();
            _overrides.Clear();
            foreach (var clipOv in _clipOverrides.Values)
                clipOv.Reader.Dispose();
            _clipOverrides.Clear();
        }
    }
}

/// <summary>
/// Deterministic audio mixer shared by real-time preview (zero-allocation) and offline export.
/// Evaluates clip/track gains, fade envelopes, and equal-power transition crossfades per 480-sample (10 ms) sub-block.
/// </summary>
public sealed class AudioMixer
{
    public const int SubBlockFrames = 480;
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const float DefaultHeadroomLinear = 0.89125094f; // -1 dB

    private readonly AudioReaderCache _readers;
    private readonly short[] _scratchPcm = new short[SubBlockFrames * Channels];
    private readonly short[] _retimedScratchPcm = new short[(SubBlockFrames * 4 + 16) * Channels];
    private readonly ContribSlot[] _contribs = new ContribSlot[64];

    private struct ContribSlot
    {
        public Clip Clip;
        public MediaAsset Asset;
        public Track Track;
        public float TransitionGain;
    }

    public AudioMixer(AudioReaderCache readers)
    {
        _readers = readers;
    }

    public void Mix(
        TimelineSnapshot snapshot,
        double t0Seconds,
        int sampleCount,
        Span<float> interleavedF32,
        MixMode mode,
        float masterVolume = 1.0f,
        PeakMeterState? peaks = null)
    {
        if (sampleCount <= 0) return;
        if (interleavedF32.Length < sampleCount * Channels)
            throw new ArgumentException("Destination buffer too small.", nameof(interleavedF32));

        float peakL = 0f;
        float peakR = 0f;
        float combinedMaster = DefaultHeadroomLinear * Math.Clamp(masterVolume, 0f, 1.5f);

        int offsetFrames = 0;
        while (offsetFrames < sampleCount)
        {
            int blockFrames = Math.Min(SubBlockFrames, sampleCount - offsetFrames);
            double blockStartSec = t0Seconds + (double)offsetFrames / SampleRate;
            double blockEndSec = blockStartSec + (double)blockFrames / SampleRate;
            double blockMidSec = 0.5 * (blockStartSec + blockEndSec);

            var blockOut = interleavedF32.Slice(offsetFrames * Channels, blockFrames * Channels);
            blockOut.Clear();

            int contribCount = GatherContributions(snapshot.Document, blockStartSec, blockEndSec, blockMidSec);
            for (int c = 0; c < contribCount; c++)
            {
                ref readonly var slot = ref _contribs[c];
                var reader = _readers.GetOrOpenForClip(slot.Clip, slot.Asset, out double readerOffsetSec, out bool isPreRetimed);
                if (reader is null) continue;

                double speed = slot.Clip.EffectiveSpeed;
                float fadeGain = ComputeClipFadeGain(slot.Clip, blockMidSec);
                float totalGain = (float)(slot.Clip.Gain * slot.Track.Gain) * fadeGain * slot.TransitionGain;
                if (totalGain <= 0.00001f) continue;

                const float inv32768 = 1.0f / 32768.0f;
                float scale = totalGain * inv32768;

                if (isPreRetimed || Math.Abs(speed - 1.0) < 1e-4)
                {
                    double sourceOffsetSec = isPreRetimed
                        ? (blockStartSec - slot.Clip.TrackStart.Seconds) + (slot.Clip.SourceIn.Seconds - readerOffsetSec) / speed
                        : (blockStartSec - slot.Clip.TrackStart.Seconds) + slot.Clip.SourceIn.Seconds - readerOffsetSec;
                    long startFrame = (long)Math.Round(sourceOffsetSec * SampleRate);

                    // Handle negative pre-roll during transition head-handle if clipped at file start
                    int dstSkipFrames = 0;
                    if (startFrame < 0)
                    {
                        dstSkipFrames = (int)Math.Min(blockFrames, -startFrame);
                        startFrame = 0;
                    }

                    int framesToRead = blockFrames - dstSkipFrames;
                    if (framesToRead <= 0) continue;

                    var scratchSpan = _scratchPcm.AsSpan(0, framesToRead * Channels);
                    scratchSpan.Clear();
                    int readFrames = reader.ReadFramesInt16(startFrame, scratchSpan);
                    if (readFrames <= 0) continue;

                    int sampleBase = dstSkipFrames * Channels;
                    int totalSamples = readFrames * Channels;
                    if (reader.Channels == 2)
                    {
                        for (int i = 0; i < totalSamples; i++)
                        {
                            blockOut[sampleBase + i] += scratchSpan[i] * scale;
                        }
                    }
                    else
                    {
                        for (int f = 0; f < readFrames; f++)
                        {
                            float mono = scratchSpan[f] * scale;
                            blockOut[sampleBase + f * 2] += mono;
                            blockOut[sampleBase + f * 2 + 1] += mono;
                        }
                    }
                }
                else
                {
                    // Real-time preview time-scaling: pitch-coupled linear resampling in [0.25x..4.0x], muted at extremes.
                    if (speed < 0.25 || speed > 4.0)
                        continue;

                    double firstSrcSec = (blockStartSec - slot.Clip.TrackStart.Seconds) * speed + slot.Clip.SourceIn.Seconds - readerOffsetSec;
                    double lastSrcSec = (blockEndSec - slot.Clip.TrackStart.Seconds) * speed + slot.Clip.SourceIn.Seconds - readerOffsetSec;
                    long firstFrame = (long)Math.Floor(firstSrcSec * SampleRate);
                    long lastFrame = (long)Math.Ceiling(lastSrcSec * SampleRate) + 1;
                    long readBase = Math.Max(0L, firstFrame);
                    if (lastFrame < readBase) continue;

                    int neededFrames = (int)Math.Min(_retimedScratchPcm.Length / Channels, (lastFrame - readBase) + 2);
                    if (neededFrames <= 0) continue;

                    var retimedSpan = _retimedScratchPcm.AsSpan(0, neededFrames * Channels);
                    retimedSpan.Clear();
                    int readFrames = reader.ReadFramesInt16(readBase, retimedSpan);
                    if (readFrames <= 0) continue;

                    double stepFramesPerOut = speed;
                    double srcPosBase = firstSrcSec * SampleRate - readBase;
                    if (reader.Channels == 2)
                    {
                        for (int f = 0; f < blockFrames; f++)
                        {
                            double pos = srcPosBase + f * stepFramesPerOut;
                            if (pos < 0.0) continue;
                            int idx = (int)pos;
                            if (idx >= readFrames) break;
                            float frac = (float)(pos - idx);
                            int i0 = idx * 2;
                            float l0 = retimedSpan[i0];
                            float r0 = retimedSpan[i0 + 1];
                            if (idx + 1 < readFrames)
                            {
                                l0 += (retimedSpan[i0 + 2] - l0) * frac;
                                r0 += (retimedSpan[i0 + 3] - r0) * frac;
                            }
                            blockOut[f * 2] += l0 * scale;
                            blockOut[f * 2 + 1] += r0 * scale;
                        }
                    }
                    else
                    {
                        for (int f = 0; f < blockFrames; f++)
                        {
                            double pos = srcPosBase + f * stepFramesPerOut;
                            if (pos < 0.0) continue;
                            int idx = (int)pos;
                            if (idx >= readFrames) break;
                            float frac = (float)(pos - idx);
                            float m0 = retimedSpan[idx];
                            if (idx + 1 < readFrames)
                                m0 += (retimedSpan[idx + 1] - m0) * frac;
                            float scaled = m0 * scale;
                            blockOut[f * 2] += scaled;
                            blockOut[f * 2 + 1] += scaled;
                        }
                    }
                }
            }

            // Master gain, hard clamp, and peak measurement
            int outSamples = blockFrames * Channels;
            for (int i = 0; i < outSamples; i += 2)
            {
                float l = Math.Clamp(blockOut[i] * combinedMaster, -1.0f, 1.0f);
                float r = Math.Clamp(blockOut[i + 1] * combinedMaster, -1.0f, 1.0f);
                blockOut[i] = l;
                blockOut[i + 1] = r;

                float al = MathF.Abs(l);
                float ar = MathF.Abs(r);
                if (al > peakL) peakL = al;
                if (ar > peakR) peakR = ar;
            }

            offsetFrames += blockFrames;
        }

        peaks?.Update(peakL, peakR);
    }

    private int GatherContributions(TimelineDocument doc, double blockStartSec, double blockEndSec, double blockMidSec)
    {
        int count = 0;
        var tracks = doc.Tracks;
        var assets = doc.Assets;
        var clips = doc.Clips;
        var transitions = doc.Transitions;

        // First scan active transitions covering blockMidSec
        for (int ti = 0; ti < transitions.Length; ti++)
        {
            var tr = transitions[ti];
            var left = FindClip(clips, tr.LeftClipId);
            var right = FindClip(clips, tr.RightClipId);
            if (left is null || right is null) continue;

            double cutSec = left.TrackEnd.Seconds;
            double halfDur = tr.Duration.Seconds * 0.5;
            double w0 = cutSec - halfDur;
            double w1 = cutSec + halfDur;
            if (blockMidSec < w0 || blockMidSec >= w1) continue;

            var track = FindTrack(tracks, tr.TrackId);
            if (track is null || track.Muted) continue;

            double p = Math.Clamp((blockMidSec - w0) / Math.Max(1e-6, tr.Duration.Seconds), 0.0, 1.0);
            float gainL = MathF.Cos((float)(Math.PI * 0.5 * p));
            float gainR = MathF.Sin((float)(Math.PI * 0.5 * p));

            TryAddContrib(ref count, left, track, assets, gainL);
            TryAddContrib(ref count, right, track, assets, gainR);
        }

        // Then regular clips overlapping [blockStartSec, blockEndSec), skipping clips already added via transition window
        for (int ci = 0; ci < clips.Length; ci++)
        {
            var clip = clips[ci];
            if (clip.TrackEnd.Seconds <= blockStartSec || clip.TrackStart.Seconds >= blockEndSec)
                continue;

            bool alreadyInTransition = false;
            for (int k = 0; k < count; k++)
            {
                if (_contribs[k].Clip.Id == clip.Id)
                {
                    alreadyInTransition = true;
                    break;
                }
            }
            if (alreadyInTransition) continue;

            var track = FindTrack(tracks, clip.TrackId);
            if (track is null || track.Muted) continue;

            TryAddContrib(ref count, clip, track, assets, 1.0f);
        }

        return count;
    }

    private void TryAddContrib(ref int count, Clip clip, Track track, System.Collections.Immutable.ImmutableArray<MediaAsset> assets, float transitionGain)
    {
        if (count >= _contribs.Length) return;
        if (track.Kind == TrackKind.Video && clip.MuteSourceAudio) return;

        var asset = FindAsset(assets, clip.AssetId);
        if (asset is null || !asset.HasAudio || asset.Kind == MediaKind.Image) return;

        _contribs[count++] = new ContribSlot
        {
            Clip = clip,
            Asset = asset,
            Track = track,
            TransitionGain = transitionGain
        };
    }

    private static float ComputeClipFadeGain(Clip clip, double tSec)
    {
        float gain = 1.0f;
        double rel = tSec - clip.TrackStart.Seconds;
        double len = clip.Length.Seconds;
        double fadeIn = clip.FadeIn.Seconds;
        double fadeOut = clip.FadeOut.Seconds;

        if (fadeIn > 0.0 && rel < fadeIn)
        {
            gain *= (float)Math.Clamp(rel / fadeIn, 0.0, 1.0);
        }
        if (fadeOut > 0.0 && rel > len - fadeOut)
        {
            gain *= (float)Math.Clamp((len - rel) / fadeOut, 0.0, 1.0);
        }
        return gain;
    }

    private static Track? FindTrack(System.Collections.Immutable.ImmutableArray<Track> tracks, Guid id)
    {
        for (int i = 0; i < tracks.Length; i++)
            if (tracks[i].Id == id) return tracks[i];
        return null;
    }

    private static MediaAsset? FindAsset(System.Collections.Immutable.ImmutableArray<MediaAsset> assets, Guid id)
    {
        for (int i = 0; i < assets.Length; i++)
            if (assets[i].Id == id) return assets[i];
        return null;
    }

    private static Clip? FindClip(System.Collections.Immutable.ImmutableArray<Clip> clips, Guid id)
    {
        for (int i = 0; i < clips.Length; i++)
            if (clips[i].Id == id) return clips[i];
        return null;
    }
}
