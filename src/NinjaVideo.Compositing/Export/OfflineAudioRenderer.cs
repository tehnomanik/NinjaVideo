using System.Buffers.Binary;
using NinjaVideo.Audio;
using NinjaVideo.Core;
using NinjaVideo.Media;

namespace NinjaVideo.Compositing;

/// <summary>
/// Offline audio renderer using AudioMixer (MixMode.Offline) to emit a 48 kHz stereo pcm_s16le WAV
/// padded/truncated to exact exported video duration (totalFrames / presetFps).
/// </summary>
public static class OfflineAudioRenderer
{
    public const int ChunkSeconds = 10;

    public static async Task RenderToWavAsync(
        TimelineSnapshot snapshot,
        long totalVideoFrames,
        Rational presetFps,
        MediaCachePaths cachePaths,
        string ffmpegPath,
        string outputWavPath,
        CancellationToken cancellationToken = default,
        double rangeStartSeconds = 0.0)
    {
        double durSec = Math.Max(0.0, totalVideoFrames / Math.Max(1e-6, presetFps.ToDouble()));
        long totalSamples = Math.Max(0L, (long)Math.Round(durSec * AudioMixer.SampleRate));
        double exportStartSec = Math.Max(0.0, rangeStartSeconds);
        double exportEndSec = exportStartSec + durSec;

        // Compute required source range per asset overlapping [exportStartSec, exportEndSec] so uncached
        // long movies only extract the exported In..Out audio slice rather than the entire multi-hour file.
        var tempRangeWavs = new List<string>();
        var rangeByAssetId = new Dictionary<Guid, (double MinSrc, double MaxSrc)>();
        var retimedClips = new List<(Clip Clip, MediaAsset Asset, double MinSrc, double MaxSrc)>();
        var assetById = new Dictionary<Guid, MediaAsset>(snapshot.Document.Assets.Length);
        foreach (var asset in snapshot.Document.Assets)
            assetById[asset.Id] = asset;

        foreach (var clip in snapshot.Document.Clips)
        {
            double cStart = clip.TrackStart.Seconds;
            double cEnd = clip.TrackEnd.Seconds;
            if (cEnd <= exportStartSec - 5.0 || cStart >= exportEndSec + 5.0) continue;
            if (!assetById.TryGetValue(clip.AssetId, out var clipAsset) || !clipAsset.HasAudio || clipAsset.Kind == MediaKind.Image)
                continue;

            double clipRelStart = Math.Max(0.0, exportStartSec - cStart);
            double clipRelEnd = Math.Min(clip.Length.Seconds, exportEndSec - cStart);
            if (clipRelEnd <= clipRelStart) continue;

            double speed = clip.EffectiveSpeed;
            double s0 = Math.Max(0.0, clip.SourceIn.Seconds + clipRelStart * speed - 0.5);
            double s1 = Math.Max(s0 + 0.1, clip.SourceIn.Seconds + clipRelEnd * speed + 0.5);

            if (Math.Abs(speed - 1.0) >= 1e-4)
            {
                if (!clip.MuteSourceAudio)
                    retimedClips.Add((clip, clipAsset, s0, s1));
                continue;
            }

            if (rangeByAssetId.TryGetValue(clip.AssetId, out var cur))
                rangeByAssetId[clip.AssetId] = (Math.Min(cur.MinSrc, s0), Math.Max(cur.MaxSrc, s1));
            else
                rangeByAssetId[clip.AssetId] = (s0, s1);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputWavPath)!);
        using var readers = new AudioReaderCache(cachePaths);

        try
        {
            foreach (var (rClip, rAsset, rMinSrc, rMaxSrc) in retimedClips)
            {
                if (string.IsNullOrWhiteSpace(rAsset.Fingerprint) || !File.Exists(rAsset.OriginalPath))
                    continue;

                string cacheId = AssetFingerprint.GetCacheId(rAsset.Fingerprint);
                string wavCachePath = cachePaths.GetAudioCachePath(cacheId);
                string? atempoFilter = MediaJobs.BuildAtempoFilter(rClip.EffectiveSpeed);

                double clampedMax = rAsset.Duration > TimeCode.Zero
                    ? Math.Min(rAsset.Duration.Seconds + 0.25, rMaxSrc)
                    : rMaxSrc;
                double spanDur = Math.Max(0.2, clampedMax - rMinSrc);

                string tempClipWav = $"{outputWavPath}.retimed-{rClip.Id:N}.wav";
                tempRangeWavs.Add(tempClipWav);
                var outcome = await MediaJobs.RunRangeAudioExtractAsync(
                    ffmpegPath,
                    rAsset,
                    rMinSrc,
                    spanDur,
                    tempClipWav,
                    cancellationToken,
                    audioFilter: atempoFilter,
                    inputPathOverride: File.Exists(wavCachePath) ? wavCachePath : null).ConfigureAwait(false);
                if (!outcome.Succeeded)
                    throw new InvalidDataException($"Retimed audio extraction failed for '{Path.GetFileName(rAsset.OriginalPath)}': {outcome.ErrorTail}");

                var sliceReader = AudioWaveReader.Open(tempClipWav);
                readers.RegisterClipOverride(rClip.Id, sliceReader, rMinSrc);
            }

            foreach (var asset in snapshot.Document.Assets)
            {
                if (!asset.HasAudio || asset.Kind == MediaKind.Image || !rangeByAssetId.TryGetValue(asset.Id, out var srcRange))
                    continue;
                if (string.IsNullOrWhiteSpace(asset.Fingerprint) || !File.Exists(asset.OriginalPath))
                    continue;

                string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
                string wavCachePath = cachePaths.GetAudioCachePath(cacheId);
                if (File.Exists(wavCachePath))
                    continue;

                double clampedMax = asset.Duration > TimeCode.Zero
                    ? Math.Min(asset.Duration.Seconds + 0.25, srcRange.MaxSrc)
                    : srcRange.MaxSrc;
                double spanDur = Math.Max(0.2, clampedMax - srcRange.MinSrc);

                string tempSliceWav = $"{outputWavPath}.slice-{asset.Id:N}.wav";
                tempRangeWavs.Add(tempSliceWav);
                var outcome = await MediaJobs.RunRangeAudioExtractAsync(
                    ffmpegPath,
                    asset,
                    srcRange.MinSrc,
                    spanDur,
                    tempSliceWav,
                    cancellationToken).ConfigureAwait(false);
                if (!outcome.Succeeded)
                    throw new InvalidDataException($"Audio range extraction failed for '{Path.GetFileName(asset.OriginalPath)}': {outcome.ErrorTail}");

                var sliceReader = AudioWaveReader.Open(tempSliceWav);
                readers.RegisterOverride(asset.Fingerprint, sliceReader, srcRange.MinSrc);
            }

            var mixer = new AudioMixer(readers);

            int chunkMaxSamples = AudioMixer.SampleRate * ChunkSeconds;
            float[] mixBuf = new float[chunkMaxSamples * AudioMixer.Channels];
            byte[] pcmBytes = new byte[chunkMaxSamples * AudioMixer.Channels * 2];

            await using var fs = new FileStream(outputWavPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            WriteWavHeader(fs, AudioMixer.SampleRate, AudioMixer.Channels, totalSamples * AudioMixer.Channels * 2L);

            long writtenSamples = 0;
            while (writtenSamples < totalSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int chunkSamples = (int)Math.Min(chunkMaxSamples, totalSamples - writtenSamples);
                double t0Sec = exportStartSec + (double)writtenSamples / AudioMixer.SampleRate;

                var floatSpan = mixBuf.AsSpan(0, chunkSamples * AudioMixer.Channels);
                floatSpan.Clear();
                mixer.Mix(snapshot, t0Sec, chunkSamples, floatSpan, MixMode.Offline, masterVolume: 1.0f);

                int sampleCountTotal = chunkSamples * AudioMixer.Channels;
                for (int i = 0; i < sampleCountTotal; i++)
                {
                    float s = Math.Clamp(mixBuf[i], -1.0f, 1.0f);
                    short pcm = (short)Math.Clamp((int)Math.Round(s * 32767.0f), short.MinValue, short.MaxValue);
                    BinaryPrimitives.WriteInt16LittleEndian(pcmBytes.AsSpan(i * 2, 2), pcm);
                }

                await fs.WriteAsync(pcmBytes.AsMemory(0, sampleCountTotal * 2), cancellationToken).ConfigureAwait(false);
                writtenSamples += chunkSamples;
            }

            await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            readers.Dispose();
            foreach (string tmp in tempRangeWavs)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }

    private static void WriteWavHeader(Stream fs, int sampleRate, int channels, long dataBytes)
    {
        uint safeData = (uint)Math.Min(uint.MaxValue - 36, Math.Max(0, dataBytes));
        Span<byte> hdr = stackalloc byte[44];
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 36u + safeData);
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[28..32], sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[32..34], (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], 16);
        "data"u8.CopyTo(hdr[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[40..44], safeData);
        fs.Write(hdr);
    }
}
