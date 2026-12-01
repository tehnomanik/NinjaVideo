using System.Buffers.Binary;
using NinjaVideo.Core;
using NinjaVideo.Media;
using Xunit;

namespace NinjaVideo.Audio.Tests;

public class AudioEngineTests : IDisposable
{
    private readonly string _tempDir;

    public AudioEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NinjaVideoAudioTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void AudioMixer_RealtimeMode_AllocatesZeroBytesPerBlock()
    {
        var (paths, cachePaths, doc, _) = CreateTestAudioTimeline(durationSeconds: 10.0, initialGain: 0.8);
        using var readers = new AudioReaderCache(cachePaths);
        var mixer = new AudioMixer(readers);
        var snap = new TimelineSnapshot(1, doc);
        float[] buf = new float[AudioMixer.SubBlockFrames * 2];

        // Warm up reader cache before measuring realtime mix allocations
        mixer.Mix(snap, 0.0, AudioMixer.SubBlockFrames, buf, MixMode.Realtime);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            mixer.Mix(snap, i * 0.01, AudioMixer.SubBlockFrames, buf, MixMode.Realtime);
        }
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0L, after - before);
    }

    [Fact]
    public async Task GcStormTest_ForcedGen2AndLohAllocations_ProducesZeroAudioDropouts()
    {
        var (_, cachePaths, doc, _) = CreateTestAudioTimeline(durationSeconds: 10.0, initialGain: 0.75);
        var snap = new TimelineSnapshot(1, doc);

        using var output = new MiniaudioOutput(useNullDevice: true);
        using var readers = new AudioReaderCache(cachePaths);
        var mixer = new AudioMixer(readers);
        using var feeder = new AudioFeeder(output, mixer, () => Volatile.Read(ref snap));

        feeder.PostPlay();
        await Task.Delay(80); // let feeder prefill 150 ms

        float[] period = new float[480 * 2];
        double maxAbs = 0;

        for (int p = 0; p < 150; p++) // 1.5 s of 10 ms periods
        {
            // Force heavy Gen2 + LOH GC pressure on worker thread while callback drains
            byte[] loh = new byte[120_000];
            loh[0] = (byte)p;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            output.PumpFrames(480, period);
            for (int i = 0; i < period.Length; i++)
            {
                double a = Math.Abs(period[i]);
                if (a > maxAbs) maxAbs = a;
                Assert.False(float.IsNaN(period[i]) || float.IsInfinity(period[i]));
            }

            await Task.Delay(5);
        }

        Assert.Equal(0L, output.AudioDropouts);
        Assert.True(maxAbs > 0.05, "Expected audible audio signal during GC storm.");
    }

    [Fact]
    public void StandbyRingSwap_EditsBecomeAudibleWithin100ms_WithoutRewindingIndices()
    {
        var (_, cachePaths, doc1, clipId) = CreateTestAudioTimeline(durationSeconds: 10.0, initialGain: 0.2);
        var doc2 = new SetClipPropsCommand(clipId, 1.2, TimeCode.Zero, TimeCode.Zero, false)
            .Bind(doc1)
            .Apply(doc1);

        TimelineSnapshot currentSnap = new(1, doc1);

        using var output = new MiniaudioOutput(useNullDevice: true);
        using var readers = new AudioReaderCache(cachePaths);
        var mixer = new AudioMixer(readers);
        using var feeder = new AudioFeeder(output, mixer, () => Volatile.Read(ref currentSnap), startBackgroundThread: false);

        feeder.PostPlay();
        feeder.StepOnce();

        float[] period = new float[480 * 2];
        // Pump 1 period to apply initial play seek swap
        output.PumpFrames(480, period);
        feeder.StepOnce();

        int initialRing = output.ActiveRing;
        ulong prevReadIdx = output.GetRingReadIndex(initialRing);

        // Pump 5 periods of 0.2 gain
        float lowPeak = 0f;
        for (int i = 0; i < 5; i++)
        {
            output.PumpFrames(480, period);
            ulong curReadIdx = output.GetRingReadIndex(initialRing);
            Assert.True(curReadIdx >= prevReadIdx, "Ring readIndex moved backwards!");
            prevReadIdx = curReadIdx;
            feeder.StepOnce();
            lowPeak = Math.Max(lowPeak, MaxAbs(period));
        }

        // Publish snapshot v2 (gain 0.2 -> 1.2)
        Volatile.Write(ref currentSnap, new TimelineSnapshot(2, doc2));
        feeder.StepOnce();
        Assert.True(output.IsSwapPending);

        // Pump up to 10 periods (100 ms); verify swap completes <= 100 ms and amplitude jumps cleanly
        float highPeak = 0f;
        for (int i = 0; i < 10; i++)
        {
            output.PumpFrames(480, period);
            feeder.StepOnce();
            highPeak = Math.Max(highPeak, MaxAbs(period));
        }

        Assert.Equal(1 - initialRing, output.ActiveRing);
        Assert.False(output.IsSwapPending);
        Assert.Equal(0L, output.AudioDropouts);
        Assert.True(highPeak > lowPeak * 3.0f, $"Expected high gain after swap (low={lowPeak:F3}, high={highPeak:F3}).");
    }

    [Fact]
    public async Task RapidEditBurst_60HzSnapshotChangesFor5Seconds_HoldsReuseHandshakeAndCoalesces()
    {
        var (_, cachePaths, doc1, clipId) = CreateTestAudioTimeline(durationSeconds: 15.0, initialGain: 0.5);
        TimelineSnapshot currentSnap = new(1, doc1);

        using var output = new MiniaudioOutput(useNullDevice: true);
        using var readers = new AudioReaderCache(cachePaths);
        var mixer = new AudioMixer(readers);
        using var feeder = new AudioFeeder(output, mixer, () => Volatile.Read(ref currentSnap));

        feeder.PostPlay();
        await Task.Delay(50);

        float[] period = new float[480 * 2];
        var doc = doc1;
        long version = 2;

        // 5 seconds at ~60 Hz (300 rapid gain edits) while pumping audio every ~10 ms
        for (int tick = 0; tick < 300; tick++)
        {
            double nextGain = 0.2 + (tick % 10) * 0.1;
            doc = new SetClipPropsCommand(clipId, nextGain, TimeCode.Zero, TimeCode.Zero, false)
                .Bind(doc)
                .Apply(doc);
            Volatile.Write(ref currentSnap, new TimelineSnapshot(version++, doc));

            output.PumpFrames(480, period);
            for (int i = 0; i < period.Length; i++)
                Assert.False(float.IsNaN(period[i]) || float.IsInfinity(period[i]));

            await Task.Delay(16);
        }

        // Pump a couple more periods so final coalesced swap lands
        for (int i = 0; i < 10; i++)
        {
            output.PumpFrames(480, period);
            await Task.Delay(10);
        }

        Assert.Equal(0L, output.AudioDropouts);
        Assert.True(output.SwapsApplied >= 2, $"Expected coalesced swaps to apply, got {output.SwapsApplied}.");
        Assert.True(output.SwapsApplied < 300, "Expected rapid 60 Hz edits to coalesce rather than swapping 300 times.");
    }

    [Fact]
    public void SeekDuringPlayback_EmitsSilenceGapAndResetsClockWithoutDropouts()
    {
        var (_, cachePaths, doc, _) = CreateTestAudioTimeline(durationSeconds: 10.0, initialGain: 1.0);
        var snap = new TimelineSnapshot(1, doc);

        using var output = new MiniaudioOutput(useNullDevice: true);
        using var readers = new AudioReaderCache(cachePaths);
        var mixer = new AudioMixer(readers);
        using var feeder = new AudioFeeder(output, mixer, () => snap, startBackgroundThread: false);

        feeder.PostPlay();
        feeder.StepOnce();

        float[] period = new float[480 * 2];
        output.PumpFrames(480, period); // initial play swap
        feeder.StepOnce();
        output.PumpFrames(480, period);
        Assert.True(MaxAbs(period) > 0.1f);

        // Seek to 4.0 s
        feeder.PostSeek(TimeCode.FromSeconds(4.0));
        feeder.StepOnce();

        // Period immediately after seek emits ~10 ms silence and resets clock to 4.0 s (192000 frames)
        output.PumpFrames(480, period);
        Assert.Equal(0f, MaxAbs(period));
        Assert.Equal(192000L, output.ConsumedSamples);

        feeder.StepOnce();
        output.PumpFrames(480, period);
        Assert.True(MaxAbs(period) > 0.1f);
        Assert.Equal(0L, output.AudioDropouts);
    }

    [Fact]
    public void Underrun_FollowedBySnapshotEdit_SwapAppliesAndAudioResumesWithoutClockFreeze()
    {
        var (_, cachePaths, doc1, clipId) = CreateTestAudioTimeline(durationSeconds: 10.0, initialGain: 0.4);
        var doc2 = new SetClipPropsCommand(clipId, 1.0, TimeCode.Zero, TimeCode.Zero, false)
            .Bind(doc1)
            .Apply(doc1);

        TimelineSnapshot currentSnap = new(1, doc1);

        using var output = new MiniaudioOutput(useNullDevice: true);
        using var readers = new AudioReaderCache(cachePaths);
        var mixer = new AudioMixer(readers);
        using var feeder = new AudioFeeder(output, mixer, () => Volatile.Read(ref currentSnap), startBackgroundThread: false);

        // Start playback (prefills 7200 frames = 15 periods), then drain completely into underrun without stepping feeder
        feeder.PostPlay();
        feeder.StepOnce();

        float[] period = new float[480 * 2];
        for (int i = 0; i < 20; i++)
            output.PumpFrames(480, period);

        Assert.True(output.AudioDropouts > 0, "Expected underrun after draining ring.");
        long consumedAtUnderrun = output.ConsumedSamples;

        // Publish snapshot edit while ring is empty (underrun state)
        Volatile.Write(ref currentSnap, new TimelineSnapshot(2, doc2));
        feeder.StepOnce();

        // Pump several periods: swap MUST apply and clock MUST advance (not frozen!)
        float resumedPeak = 0f;
        for (int i = 0; i < 6; i++)
        {
            output.PumpFrames(480, period);
            feeder.StepOnce();
            resumedPeak = Math.Max(resumedPeak, MaxAbs(period));
        }

        Assert.False(output.IsSwapPending);
        Assert.True(output.ConsumedSamples > consumedAtUnderrun, "Audio clock remained frozen after underrun + edit.");
        Assert.True(resumedPeak > 0.1f, "Expected audio output to resume after swap.");
    }

    private static float MaxAbs(ReadOnlySpan<float> samples)
    {
        float m = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float a = MathF.Abs(samples[i]);
            if (a > m) m = a;
        }
        return m;
    }

    private (AppDataPaths Paths, MediaCachePaths CachePaths, TimelineDocument Doc, Guid ClipId) CreateTestAudioTimeline(
        double durationSeconds,
        double initialGain)
    {
        var paths = new AppDataPaths(Path.Combine(_tempDir, Guid.NewGuid().ToString("N")));
        paths.EnsureDirectoriesExist();
        var cachePaths = new MediaCachePaths(paths);

        string dummySrc = Path.Combine(_tempDir, $"src_{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(dummySrc, [1, 2, 3]);
        string fp = AssetFingerprint.ComputeFingerprint(dummySrc);
        string cacheId = AssetFingerprint.GetCacheId(fp);

        string wavPath = cachePaths.GetAudioCachePath(cacheId);
        WriteSineWav(wavPath, sampleRate: 48000, channels: 2, durationSeconds: durationSeconds, frequencyHz: 440.0);

        var asset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Audio, dummySrc, fp,
            TimeCode.FromSeconds(durationSeconds), Rational.Fps30, 0, 0, 0, "bt709",
            HasAudio: true);

        var doc = TimelineDocument.CreateDefault();
        doc = new AddAssetCommand(asset).Apply(doc);
        Guid a1 = doc.Tracks.First(t => t.Kind == TrackKind.Audio).Id;
        Guid clipId = Guid.NewGuid();
        doc = new AddClipCommand(new Clip(
            clipId, asset.Id, a1, TimeCode.Zero, TimeCode.FromSeconds(durationSeconds),
            TimeCode.Zero, initialGain, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);

        return (paths, cachePaths, doc, clipId);
    }

    private static void WriteSineWav(string path, int sampleRate, int channels, double durationSeconds, double frequencyHz)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        int totalFrames = (int)(sampleRate * durationSeconds);
        int dataBytes = totalFrames * channels * 2;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        Span<byte> hdr = stackalloc byte[44];
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[4..8], 36 + dataBytes);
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
        BinaryPrimitives.WriteInt32LittleEndian(hdr[40..44], dataBytes);
        fs.Write(hdr);

        byte[] buf = new byte[4096 * channels * 2];
        int frame = 0;
        while (frame < totalFrames)
        {
            int batch = Math.Min(4096, totalFrames - frame);
            for (int i = 0; i < batch; i++)
            {
                double t = (double)(frame + i) / sampleRate;
                short s = (short)(Math.Sin(2.0 * Math.PI * frequencyHz * t) * 20000);
                for (int c = 0; c < channels; c++)
                {
                    int off = (i * channels + c) * 2;
                    BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off, 2), s);
                }
            }
            fs.Write(buf, 0, batch * channels * 2);
            frame += batch;
        }
    }

    [Fact]
    public void TransitionAudioCrossfade_EqualPowerAtMidpointWithinHalfDb_AndMuteSourceAudioExcluded()
    {
        var paths = new AppDataPaths(Path.Combine(_tempDir, "tr_audio"));
        paths.EnsureDirectoriesExist();
        var cachePaths = new MediaCachePaths(paths);

        string fileSin = Path.Combine(_tempDir, "sin440.wav");
        string fileCos = Path.Combine(_tempDir, "cos440.wav");
        File.WriteAllBytes(fileSin, [1]);
        File.WriteAllBytes(fileCos, [1, 2]);
        string fpSin = AssetFingerprint.ComputeFingerprint(fileSin);
        string fpCos = AssetFingerprint.ComputeFingerprint(fileCos);

        WriteTrigWav(cachePaths.GetAudioCachePath(AssetFingerprint.GetCacheId(fpSin)), 48000, 2, 10.0, 440.0, cosine: false);
        WriteTrigWav(cachePaths.GetAudioCachePath(AssetFingerprint.GetCacheId(fpCos)), 48000, 2, 10.0, 440.0, cosine: true);

        var assetSin = new MediaAsset(Guid.NewGuid(), MediaKind.Video, fileSin, fpSin, TimeCode.FromSeconds(10), Rational.Fps30, 1280, 720, 0, "bt709", HasAudio: true);
        var assetCos = new MediaAsset(Guid.NewGuid(), MediaKind.Video, fileCos, fpCos, TimeCode.FromSeconds(10), Rational.Fps30, 1280, 720, 0, "bt709", HasAudio: true);

        var doc = TimelineDocument.CreateDefault();
        doc = new AddAssetCommand(assetSin).Apply(doc);
        doc = new AddAssetCommand(assetCos).Apply(doc);
        Guid v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var fps = doc.Settings.Fps;

        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        // Cut at t=3.0 s, 2.0 s handles on both sides, 1.0 s CrossFade -> [2.5, 3.5)
        doc = new AddClipCommand(new Clip(leftId, assetSin.Id, v1, TimeCode.Zero, TimeCode.FromSeconds(3), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        doc = new AddClipCommand(new Clip(rightId, assetCos.Id, v1, TimeCode.FromSeconds(2), TimeCode.FromSeconds(3), TimeCode.FromSeconds(3), 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);

        var tr = new Transition(Guid.NewGuid(), v1, leftId, rightId, TransitionType.CrossFade, TimeCode.FromSeconds(1));
        var docWithTr = new AddTransitionCommand(tr).Apply(doc);

        using var readers = new AudioReaderCache(cachePaths);
        var mixer = new AudioMixer(readers);

        // Measure dry single-clip RMS at t=1.0s and crossfaded RMS at p=0.5 (t=2.995..3.005s)
        float[] dryBuf = new float[480 * 2];
        float[] midBuf = new float[480 * 2];
        mixer.Mix(new TimelineSnapshot(1, doc), 1.0, 480, dryBuf, MixMode.Offline, masterVolume: 1.0f);
        mixer.Mix(new TimelineSnapshot(2, docWithTr), 2.995, 480, midBuf, MixMode.Offline, masterVolume: 1.0f);

        double rmsDry = ComputeRms(dryBuf);
        double rmsMid = ComputeRms(midBuf);
        double diffDb = 20.0 * Math.Log10(rmsMid / Math.Max(1e-9, rmsDry));
        Assert.InRange(diffDb, -0.5, 0.5);

        // Verify MuteSourceAudio excludes left clip contribution completely during transition
        var mutedLeftDoc = new SetClipPropsCommand(leftId, 1.0, TimeCode.Zero, TimeCode.Zero, MuteSourceAudio: true)
            .Bind(docWithTr)
            .Apply(docWithTr);
        float[] mutedLeftMidBuf = new float[480 * 2];
        mixer.Mix(new TimelineSnapshot(3, mutedLeftDoc), 2.995, 480, mutedLeftMidBuf, MixMode.Offline, masterVolume: 1.0f);

        // With left muted, only right contributes sin(pi/4) ≈ 0.707 (-3 dB relative to dry)
        double rmsMuted = ComputeRms(mutedLeftMidBuf);
        double mutedDb = 20.0 * Math.Log10(rmsMuted / Math.Max(1e-9, rmsDry));
        Assert.InRange(mutedDb, -3.5, -2.5);
    }

    private static double ComputeRms(float[] samples)
    {
        double sum = 0.0;
        for (int i = 0; i < samples.Length; i++)
            sum += samples[i] * samples[i];
        return Math.Sqrt(sum / Math.Max(1, samples.Length));
    }

    private static void WriteTrigWav(string path, int sampleRate, int channels, double durationSeconds, double frequencyHz, bool cosine)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        int totalFrames = (int)(sampleRate * durationSeconds);
        int dataBytes = totalFrames * channels * 2;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        Span<byte> hdr = stackalloc byte[44];
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], 1);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[28..32], sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[32..34], (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], 16);
        "data"u8.CopyTo(hdr[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[40..44], dataBytes);
        fs.Write(hdr);

        byte[] buf = new byte[4096 * channels * 2];
        int frame = 0;
        while (frame < totalFrames)
        {
            int batch = Math.Min(4096, totalFrames - frame);
            for (int i = 0; i < batch; i++)
            {
                double phase = 2.0 * Math.PI * frequencyHz * (frame + i) / sampleRate;
                short s = (short)((cosine ? Math.Cos(phase) : Math.Sin(phase)) * 18000);
                for (int c = 0; c < channels; c++)
                {
                    int off = (i * channels + c) * 2;
                    BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(off, 2), s);
                }
            }
            fs.Write(buf, 0, batch * channels * 2);
            frame += batch;
        }
    }
}
