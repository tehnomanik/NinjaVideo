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

        // Ensure every referenced audio-bearing asset has its extracted 48k stereo PCM WAV in cache
        var referencedAudioAssetIds = new HashSet<Guid>();
        foreach (var clip in snapshot.Document.Clips)
            referencedAudioAssetIds.Add(clip.AssetId);

        foreach (var asset in snapshot.Document.Assets)
        {
            if (!asset.HasAudio || asset.Kind == MediaKind.Image || !referencedAudioAssetIds.Contains(asset.Id))
                continue;
            if (string.IsNullOrWhiteSpace(asset.Fingerprint) || !File.Exists(asset.OriginalPath))
                continue;

            string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
            string wavCachePath = cachePaths.GetAudioCachePath(cacheId);
            if (!File.Exists(wavCachePath))
            {
                var ctx = new JobExecutionContext(0, _ => { }, cancellationToken);
                var outcome = await MediaJobs.RunAudioCacheAsync(ffmpegPath, asset, cachePaths, ctx).ConfigureAwait(false);
                if (!outcome.Succeeded)
                    throw new InvalidDataException($"Audio extraction failed for '{Path.GetFileName(asset.OriginalPath)}': {outcome.ErrorTail}");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputWavPath)!);
        using var readers = new AudioReaderCache(cachePaths);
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
            double t0Sec = Math.Max(0.0, rangeStartSeconds) + (double)writtenSamples / AudioMixer.SampleRate;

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
