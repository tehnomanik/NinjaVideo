using NinjaVideo.Audio;
using NinjaVideo.Compositing;
using NinjaVideo.Core;
using NinjaVideo.Media;
using SkiaSharp;
using Xunit;

namespace NinjaVideo.GoldenTests;

public class CompositorContractTests : IDisposable
{
    private readonly string _tempDir;

    public CompositorContractTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NinjaVideoGoldenTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void NullFrameResolver_ReturnsInvalidWithoutThrowing()
    {
        var asset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Video, "/a.mp4", "1-1",
            TimeCode.FromSeconds(5), Rational.Fps30, 1920, 1080, 0, "bt709");

        using var frame = NullFrameResolver.Instance.ResolveVideoFrame(asset, TimeCode.Zero, 1, allowStale: true);
        Assert.False(frame.IsValid);
    }

    [Fact]
    public void Compositor_EmptyTimeline_RendersDeterministicBlackFrame()
    {
        var compositor = new Compositor();
        var snap = new TimelineSnapshot(1, TimelineDocument.CreateDefault());
        using var target = new SKBitmap(320, 180, SKColorType.Bgra8888, SKAlphaType.Premul);

        var info = compositor.Render(snap, TimeCode.Zero, target, NullFrameResolver.Instance);
        Assert.Equal(0, info.ActiveVideoLayers);
        Assert.False(info.UsedStaleFrame);
        Assert.Equal(SKColors.Black, target.GetPixel(160, 90));
    }

    [Fact]
    public void DegradationLadder_EscalatesUnderLoadAndRecoversWhenFast()
    {
        var ladder = new DegradationLadder();
        Assert.Equal(0, ladder.CurrentLevel);

        // 3 consecutive frames over budget -> Level 1
        for (int i = 0; i < 3; i++)
            ladder.RecordFrameTiming(renderMs: 40.0, frameBudgetMs: 33.3, frameIntervalSec: 1.0 / 30.0);
        Assert.Equal(1, ladder.CurrentLevel);
        Assert.Equal(2, ladder.FrameStride);

        // Still over budget for > 2s -> Level 2 (270p)
        for (int i = 0; i < 65; i++)
            ladder.RecordFrameTiming(renderMs: 40.0, frameBudgetMs: 33.3, frameIntervalSec: 1.0 / 30.0);
        Assert.Equal(2, ladder.CurrentLevel);
        Assert.Equal(0.5, ladder.ResolutionScale);

        // 2+ seconds within budget -> recovers to Level 1, then another 2+ s -> Level 0
        for (int i = 0; i < 65; i++)
            ladder.RecordFrameTiming(renderMs: 2.0, frameBudgetMs: 33.3, frameIntervalSec: 1.0 / 30.0);
        Assert.Equal(1, ladder.CurrentLevel);

        for (int i = 0; i < 65; i++)
            ladder.RecordFrameTiming(renderMs: 2.0, frameBudgetMs: 33.3, frameIntervalSec: 1.0 / 30.0);
        Assert.Equal(0, ladder.CurrentLevel);
    }

    [Fact]
    public async Task ClipDecoder_HeadToFullProxyHandoff_ContinuesSeamlesslyPast15Seconds()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "handoff_18s.mp4");
        var gen = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=18",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-y", src
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(30));
        Assert.Equal(0, gen.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "handoff_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var asset = (await new FfprobeService(binaries.FfprobePath).ProbeAsync(src)).Asset;
        var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);

        // Phase 1: build only proxy-head.mkv (15 s)
        var headOutcome = await MediaJobs.RunProxyTranscodeAsync(
            binaries.FfmpegPath, asset, Rational.Fps30, cachePaths, hwProbe, headOnly: true,
            new JobExecutionContext(0, _ => { }, CancellationToken.None));
        Assert.True(headOutcome.Succeeded);

        int generation = 0;
        double currentSrcTime = 14.0;
        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);

        using var pool = new GlobalFramePool();
        using var decoder = new ClipDecoder(
            asset.Id,
            pool,
            () =>
            {
                string full = cachePaths.GetProxyPath(cacheId);
                if (File.Exists(full)) return full;
                string head = cachePaths.GetHeadProxyPath(cacheId);
                return Volatile.Read(ref currentSrcTime) < 15.0 && File.Exists(head) ? head : null;
            },
            () => Volatile.Read(ref generation),
            asset.ColorMatrix);

        // Request at t = 14.0 s on proxy-head.mkv
        decoder.Request(14.0, snapshotVersion: 1);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        PinnedFrameBuffer? headFrame = null;
        while (DateTime.UtcNow < deadline)
        {
            headFrame = decoder.TryGetFrame(14.0, allowStale: false, out _);
            if (headFrame is not null) break;
            await Task.Delay(30);
        }
        Assert.NotNull(headFrame);
        headFrame!.Release();
        Assert.EndsWith("proxy-head.mkv", decoder.OpenedProxyPath!, StringComparison.OrdinalIgnoreCase);

        // Phase 2: full proxy.mkv lands and decoder generation bumps
        var fullOutcome = await MediaJobs.RunProxyTranscodeAsync(
            binaries.FfmpegPath, asset, Rational.Fps30, cachePaths, hwProbe, headOnly: false,
            new JobExecutionContext(0, _ => { }, CancellationToken.None));
        Assert.True(fullOutcome.Succeeded);
        Interlocked.Increment(ref generation);

        // Request at t = 16.5 s (past the 15 s head-proxy boundary!)
        Volatile.Write(ref currentSrcTime, 16.5);
        decoder.Request(16.5, snapshotVersion: 1);
        deadline = DateTime.UtcNow.AddSeconds(10);
        PinnedFrameBuffer? fullFrame = null;
        while (DateTime.UtcNow < deadline)
        {
            fullFrame = decoder.TryGetFrame(16.5, allowStale: false, out _);
            if (fullFrame is not null) break;
            await Task.Delay(30);
        }
        Assert.NotNull(fullFrame);
        Assert.True(fullFrame!.PtsSeconds >= 16.4);
        fullFrame.Release();
        Assert.EndsWith("proxy.mkv", decoder.OpenedProxyPath!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PlaybackController_SequentialVideoPlayback_DoesNotSeekThrashOrDropFrames()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "seq_play_4s.mp4");
        var gen = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=4",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-y", src
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(30));
        Assert.Equal(0, gen.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "seq_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var asset = (await new FfprobeService(binaries.FfprobePath).ProbeAsync(src)).Asset;
        var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);

        var proxyOutcome = await MediaJobs.RunProxyTranscodeAsync(
            binaries.FfmpegPath, asset, Rational.Fps30, cachePaths, hwProbe, headOnly: false,
            new JobExecutionContext(0, _ => { }, CancellationToken.None));
        Assert.True(proxyOutcome.Succeeded);

        var doc = TimelineDocument.CreateDefault();
        doc = new AddAssetCommand(asset).Apply(doc);
        Guid v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        doc = new AddClipCommand(new Clip(
            Guid.NewGuid(), asset.Id, v1, TimeCode.Zero, TimeCode.FromSeconds(4),
            TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        var snap = new TimelineSnapshot(1, doc);

        using var output = new NinjaVideo.Audio.MiniaudioOutput(useNullDevice: true);
        var clock = new NinjaVideo.Audio.MasterClock(output);
        using var readers = new NinjaVideo.Audio.AudioReaderCache(cachePaths);
        var mixer = new NinjaVideo.Audio.AudioMixer(readers);
        using var feeder = new NinjaVideo.Audio.AudioFeeder(output, mixer, () => snap);
        using var pool = new GlobalFramePool();
        using var resolver = new PreviewFrameResolver(pool, cachePaths);
        var compositor = new Compositor();
        using var controller = new PlaybackController(output, clock, feeder, resolver, compositor, () => snap);

        // Warm first frame cleanly before starting timed sequential playback
        using var target = new SKBitmap(PlaybackController.BasePreviewWidth, PlaybackController.BasePreviewHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        var warmDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < warmDeadline)
        {
            var warmInfo = compositor.Render(snap, TimeCode.Zero, target, resolver);
            if (warmInfo.DrawnVideoLayers == 1 && !warmInfo.UsedStaleFrame)
                break;
            await Task.Delay(20);
        }

        long dropsBefore = controller.DroppedVideoFrames;
        int renderedFrames = 0;
        controller.FrameReady += _ => Interlocked.Increment(ref renderedFrames);

        controller.Play();
        float[] period = new float[480 * 2];
        for (int p = 0; p < 250; p++) // 2.5 s of 30fps playback (75 frames)
        {
            output.PumpFrames(480, period);
            await Task.Delay(10);
        }
        controller.Pause();

        long dropsDuringPlay = controller.DroppedVideoFrames - dropsBefore;
        Assert.True(renderedFrames >= 45, $"Expected >= 45 presented frames in 2.5s, got {renderedFrames}");
        Assert.True(dropsDuringPlay <= 3, $"Expected <= 3 dropped video frames in steady playback, got {dropsDuringPlay}");

        // Verify ClipDecoder did not seek-thrash on sequential playback (should be <= 2 seeks total)
        var slotField = typeof(PreviewFrameResolver).GetField("_decoders", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(slotField);
        var dict = (System.Collections.IDictionary)slotField!.GetValue(resolver)!;
        foreach (System.Collections.DictionaryEntry entry in dict)
        {
            var decProp = entry.Value!.GetType().GetProperty("Decoder")!;
            var decoder = (ClipDecoder)decProp.GetValue(entry.Value)!;
            Assert.Equal(0, decoder.DecodeFailures);
            Assert.True(decoder.SeekCount <= 2, $"Expected <= 2 seeks during sequential playback, got {decoder.SeekCount}");
        }
    }

    [Fact]
    public async Task PlaybackController_LiveTransactionEdit_AdoptsNewSnapshotWithin100msWithoutDropouts()
    {
        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "live_edit_appdata"));
        appPaths.EnsureDirectoriesExist();
        var cachePaths = new MediaCachePaths(appPaths);

        string dummyAudio = Path.Combine(_tempDir, "tone.wav");
        File.WriteAllBytes(dummyAudio, [1, 2, 3]);
        string fp = AssetFingerprint.ComputeFingerprint(dummyAudio);
        WriteTestWav(cachePaths.GetAudioCachePath(AssetFingerprint.GetCacheId(fp)), 48000, 2, 10.0, 440.0);

        var asset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Audio, dummyAudio, fp,
            TimeCode.FromSeconds(10), Rational.Fps30, 0, 0, 0, "bt709", HasAudio: true);

        var baseDoc = TimelineDocument.CreateDefault();
        baseDoc = new AddAssetCommand(asset).Apply(baseDoc);
        Guid a1 = baseDoc.Tracks.First(t => t.Kind == TrackKind.Audio).Id;
        var clipId = Guid.NewGuid();
        baseDoc = new AddClipCommand(new Clip(
            clipId, asset.Id, a1, TimeCode.Zero, TimeCode.FromSeconds(8),
            TimeCode.Zero, 0.8, TimeCode.Zero, TimeCode.Zero, false)).Apply(baseDoc);

        var stack = new CommandStack(baseDoc);
        using var output = new NinjaVideo.Audio.MiniaudioOutput(useNullDevice: true);
        var clock = new NinjaVideo.Audio.MasterClock(output);
        using var readers = new NinjaVideo.Audio.AudioReaderCache(cachePaths);
        var mixer = new NinjaVideo.Audio.AudioMixer(readers);
        using var feeder = new NinjaVideo.Audio.AudioFeeder(output, mixer, () => stack.PublishedSnapshot);
        using var pool = new GlobalFramePool();
        using var resolver = new PreviewFrameResolver(pool, cachePaths);
        var compositor = new Compositor();
        using var controller = new PlaybackController(output, clock, feeder, resolver, compositor, () => stack.PublishedSnapshot);

        controller.Play();
        float[] period = new float[480 * 2];
        for (int i = 0; i < 15; i++)
        {
            output.PumpFrames(480, period);
            await Task.Delay(10);
        }

        long swapsBefore = output.SwapsApplied;

        // Simulate M3 live drag transaction during playback -> standby swap lands <= 100 ms
        stack.BeginTransaction("Live gain/move edit");
        stack.PreviewInTransaction(new SetClipPropsCommand(clipId, 0.25, TimeCode.Zero, TimeCode.Zero, false));

        var deadline = DateTime.UtcNow.AddMilliseconds(150);
        while (DateTime.UtcNow < deadline && output.SwapsApplied <= swapsBefore)
        {
            output.PumpFrames(480, period);
            await Task.Delay(10);
        }

        stack.CommitTransaction();
        controller.Pause();

        Assert.True(output.SwapsApplied > swapsBefore, "Expected audio standby-ring swap after live transaction edit.");
        Assert.Equal(0L, output.AudioDropouts);
        Assert.Equal(1, stack.UndoCount);
    }

    [Fact]
    public void TransitionBlender_AllFiveTypes_DeterministicAndUnderOneMillisecondAt540p()
    {
        const int w = 960, h = 540;
        using var bmpA = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmpB = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var dst1 = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var dst2 = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);

        using (var cA = new SKCanvas(bmpA)) cA.Clear(new SKColor(40, 120, 200, 255));
        using (var cB = new SKCanvas(bmpB)) cB.Clear(new SKColor(220, 80, 60, 255));

        foreach (var type in Enum.GetValues<TransitionType>())
        {
            TransitionBlender.Blend(type, bmpA, bmpB, dst1, 0.5);
            TransitionBlender.Blend(type, bmpA, bmpB, dst2, 0.5);
            Assert.Equal(HashBitmap(dst1), HashBitmap(dst2));
        }

        // Exact pixel spot checks at midpoint p = 0.5
        TransitionBlender.Blend(TransitionType.DipToBlack, bmpA, bmpB, dst1, 0.5);
        Assert.Equal(SKColors.Black, dst1.GetPixel(480, 270));

        TransitionBlender.Blend(TransitionType.DipToWhite, bmpA, bmpB, dst1, 0.5);
        Assert.Equal(SKColors.White, dst1.GetPixel(480, 270));

        TransitionBlender.Blend(TransitionType.WipeLeft, bmpA, bmpB, dst1, 0.5);
        Assert.Equal(bmpB.GetPixel(100, 270), dst1.GetPixel(100, 270));
        Assert.Equal(bmpA.GetPixel(800, 270), dst1.GetPixel(800, 270));

        TransitionBlender.Blend(TransitionType.WipeDown, bmpA, bmpB, dst1, 0.5);
        Assert.Equal(bmpB.GetPixel(480, 100), dst1.GetPixel(480, 100));
        Assert.Equal(bmpA.GetPixel(480, 440), dst1.GetPixel(480, 440));

        TransitionBlender.Blend(TransitionType.WipeUp, bmpA, bmpB, dst1, 0.5);
        Assert.Equal(bmpA.GetPixel(480, 100), dst1.GetPixel(480, 100));
        Assert.Equal(bmpB.GetPixel(480, 440), dst1.GetPixel(480, 440));

        Assert.Equal(0.25, TransitionEase.Ease(0.25, TransitionEasing.Linear), 6);
        Assert.Equal(0.15625, TransitionEase.Ease(0.25, TransitionEasing.Smoothstep), 6);

        // 540p blend cost benchmark (< 1 ms/frame)
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 100; i++)
            TransitionBlender.Blend(TransitionType.CrossFade, bmpA, bmpB, dst1, (i % 100) / 99.0);
        sw.Stop();
        double avgMs = sw.Elapsed.TotalMilliseconds / 100.0;
        Assert.True(avgMs <= 1.0, $"Expected 540p TransitionBlender.Blend <= 1.0 ms/frame, got {avgMs:F3} ms");
    }

    [Fact]
    public void Compositor_TransitionEdgeContinuity_MatchesNoTransitionRenderAtBoundaries()
    {
        var doc = TimelineDocument.CreateDefault();
        var fps = doc.Settings.Fps;
        Guid v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;

        var imgA = new MediaAsset(Guid.NewGuid(), MediaKind.Image, "A", "1", TimeCode.Zero, fps, 640, 360, 0, "bt709");
        var imgB = new MediaAsset(Guid.NewGuid(), MediaKind.Image, "B", "2", TimeCode.Zero, fps, 640, 360, 0, "bt709");
        doc = new AddAssetCommand(imgA).Apply(doc);
        doc = new AddAssetCommand(imgB).Apply(doc);

        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        var cut = TimeCode.FromFrames(60, fps);
        var trDur = TimeCode.FromFrames(20, fps); // D/2 = 10 frames -> [50, 70)
        doc = new AddClipCommand(new Clip(leftId, imgA.Id, v1, TimeCode.Zero, cut, TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        doc = new AddClipCommand(new Clip(rightId, imgB.Id, v1, TimeCode.Zero, cut, cut, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);

        var tr = new Transition(Guid.NewGuid(), v1, leftId, rightId, TransitionType.CrossFade, trDur);
        var docWithTr = new AddTransitionCommand(tr).Apply(doc);

        using var bmpA = new SKBitmap(640, 360, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmpB = new SKBitmap(640, 360, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var cA = new SKCanvas(bmpA)) cA.Clear(SKColors.CornflowerBlue);
        using (var cB = new SKCanvas(bmpB)) cB.Clear(SKColors.Crimson);

        var resolver = new StubBitmapResolver(new Dictionary<Guid, SKBitmap> { [imgA.Id] = bmpA, [imgB.Id] = bmpB });
        using var compositor = new Compositor();
        using var targetNoTr = new SKBitmap(960, 540, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var targetWithTr = new SKBitmap(960, 540, SKColorType.Bgra8888, SKAlphaType.Premul);

        TimeCode[] boundaryTimes =
        [
            TimeCode.FromFrames(49, fps), // just before w0
            TimeCode.FromFrames(50, fps), // exact w0 (p = 0.0 -> matches left clip!)
            TimeCode.FromFrames(70, fps), // exact w1 (matches right clip!)
            TimeCode.FromFrames(71, fps)  // just after w1
        ];

        var snapNo = new TimelineSnapshot(1, doc);
        var snapTr = new TimelineSnapshot(2, docWithTr);
        foreach (var t in boundaryTimes)
        {
            compositor.Render(snapNo, t, targetNoTr, resolver);
            compositor.Render(snapTr, t, targetWithTr, resolver);
            Assert.Equal(HashBitmap(targetNoTr), HashBitmap(targetWithTr));
        }
    }

    [Fact]
    public async Task PreviewFrameResolver_TransitionPrefetch_WarmsBothPartnersAcrossCut()
    {
        var binaries = FfmpegLocator.Resolve();
        string srcA = Path.Combine(_tempDir, "tr_left.mp4");
        string srcB = Path.Combine(_tempDir, "tr_right.mp4");

        var genA = await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=blue:s=640x360:r=30:d=4", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-y", srcA],
            CancellationToken.None, TimeSpan.FromSeconds(20));
        var genB = await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=red:s=640x360:r=30:d=4", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-y", srcB],
            CancellationToken.None, TimeSpan.FromSeconds(20));
        Assert.Equal(0, genA.ExitCode);
        Assert.Equal(0, genB.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "tr_prefetch_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var ffprobe = new FfprobeService(binaries.FfprobePath);
        var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);

        var assetA = (await ffprobe.ProbeAsync(srcA)).Asset;
        var assetB = (await ffprobe.ProbeAsync(srcB)).Asset;
        Assert.True((await MediaJobs.RunProxyTranscodeAsync(binaries.FfmpegPath, assetA, Rational.Fps30, cachePaths, hwProbe, false, new JobExecutionContext(0, _ => { }, CancellationToken.None))).Succeeded);
        Assert.True((await MediaJobs.RunProxyTranscodeAsync(binaries.FfmpegPath, assetB, Rational.Fps30, cachePaths, hwProbe, false, new JobExecutionContext(0, _ => { }, CancellationToken.None))).Succeeded);

        var doc = TimelineDocument.CreateDefault();
        doc = new AddAssetCommand(assetA).Apply(doc);
        doc = new AddAssetCommand(assetB).Apply(doc);
        Guid v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        doc = new AddClipCommand(new Clip(leftId, assetA.Id, v1, TimeCode.Zero, TimeCode.FromSeconds(2), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        doc = new AddClipCommand(new Clip(rightId, assetB.Id, v1, TimeCode.FromSeconds(1), TimeCode.FromSeconds(2), TimeCode.FromSeconds(2), 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        doc = new AddTransitionCommand(new Transition(Guid.NewGuid(), v1, leftId, rightId, TransitionType.CrossFade, TimeCode.FromSeconds(1))).Apply(doc);
        var snap = new TimelineSnapshot(1, doc);

        using var output = new NinjaVideo.Audio.MiniaudioOutput(useNullDevice: true);
        var clock = new NinjaVideo.Audio.MasterClock(output);
        using var readers = new NinjaVideo.Audio.AudioReaderCache(cachePaths);
        var mixer = new NinjaVideo.Audio.AudioMixer(readers);
        using var feeder = new NinjaVideo.Audio.AudioFeeder(output, mixer, () => snap);
        using var pool = new GlobalFramePool();
        using var resolver = new PreviewFrameResolver(pool, cachePaths);
        using var compositor = new Compositor();
        using var controller = new PlaybackController(output, clock, feeder, resolver, compositor, () => snap);

        // Warm initial frame at t = 0
        using var target = new SKBitmap(960, 540, SKColorType.Bgra8888, SKAlphaType.Premul);
        var warmDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < warmDeadline)
        {
            var info = compositor.Render(snap, TimeCode.Zero, target, resolver);
            if (info.DrawnVideoLayers >= 1 && !info.UsedStaleFrame) break;
            await Task.Delay(20);
        }

        long dropsBefore = controller.DroppedVideoFrames;
        controller.Play();
        float[] period = new float[480 * 2];
        for (int p = 0; p < 300; p++) // 3.0 s across cut at t=2.0 s
        {
            output.PumpFrames(480, period);
            await Task.Delay(10);
        }
        controller.Pause();

        long dropsAcrossCut = controller.DroppedVideoFrames - dropsBefore;
        Assert.True(dropsAcrossCut <= 3, $"Expected <= 3 dropped video frames across transition cut, got {dropsAcrossCut}");
    }

    [Fact]
    public async Task PreviewFrameResolver_SameAssetTransition_UsesIndependentDecodersWithoutSeekThrash()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "same_asset.mp4");

        var gen = await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=s=960x540:r=30:d=8", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-y", src],
            CancellationToken.None, TimeSpan.FromSeconds(25));
        Assert.Equal(0, gen.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "same_asset_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var ffprobe = new FfprobeService(binaries.FfprobePath);
        var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);

        var asset = (await ffprobe.ProbeAsync(src)).Asset;
        Assert.True((await MediaJobs.RunProxyTranscodeAsync(binaries.FfmpegPath, asset, Rational.Fps30, cachePaths, hwProbe, false, new JobExecutionContext(0, _ => { }, CancellationToken.None))).Succeeded);

        var doc = TimelineDocument.CreateDefault();
        doc = new AddAssetCommand(asset).Apply(doc);
        Guid v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        // Two non-contiguous clips from the SAME asset (left at 0s, right at 4s) bridged by a 1s CrossFade
        doc = new AddClipCommand(new Clip(leftId, asset.Id, v1, TimeCode.Zero, TimeCode.FromSeconds(2), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        doc = new AddClipCommand(new Clip(rightId, asset.Id, v1, TimeCode.FromSeconds(4), TimeCode.FromSeconds(2), TimeCode.FromSeconds(2), 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        doc = new AddTransitionCommand(new Transition(Guid.NewGuid(), v1, leftId, rightId, TransitionType.CrossFade, TimeCode.FromSeconds(1))).Apply(doc);
        var snap = new TimelineSnapshot(1, doc);

        using var output = new NinjaVideo.Audio.MiniaudioOutput(useNullDevice: true);
        var clock = new NinjaVideo.Audio.MasterClock(output);
        using var readers = new NinjaVideo.Audio.AudioReaderCache(cachePaths);
        var mixer = new NinjaVideo.Audio.AudioMixer(readers);
        using var feeder = new NinjaVideo.Audio.AudioFeeder(output, mixer, () => snap);
        using var pool = new GlobalFramePool();
        using var resolver = new PreviewFrameResolver(pool, cachePaths);
        using var compositor = new Compositor();
        using var controller = new PlaybackController(output, clock, feeder, resolver, compositor, () => snap);

        using var target = new SKBitmap(960, 540, SKColorType.Bgra8888, SKAlphaType.Premul);
        var warmDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < warmDeadline)
        {
            var info = compositor.Render(snap, TimeCode.Zero, target, resolver);
            if (info.DrawnVideoLayers >= 1 && !info.UsedStaleFrame) break;
            await Task.Delay(20);
        }

        long dropsBefore = controller.DroppedVideoFrames;
        controller.Play();
        float[] period = new float[480 * 2];
        for (int p = 0; p < 300; p++) // 3.0 s across cut at t=2.0 s
        {
            output.PumpFrames(480, period);
            await Task.Delay(10);
        }
        controller.Pause();

        long dropsAcrossCut = controller.DroppedVideoFrames - dropsBefore;
        Assert.True(resolver.ActiveDecoderCount >= 2, $"Expected >= 2 independent decoders for same-asset transition, got {resolver.ActiveDecoderCount}");
        Assert.True(dropsAcrossCut <= 3, $"Expected <= 3 dropped video frames across same-asset transition cut, got {dropsAcrossCut}");

        var slotField = typeof(PreviewFrameResolver).GetField("_decoders", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var dict = (System.Collections.IDictionary)slotField.GetValue(resolver)!;
        foreach (System.Collections.DictionaryEntry entry in dict)
        {
            var decProp = entry.Value!.GetType().GetProperty("Decoder")!;
            var decoder = (ClipDecoder)decProp.GetValue(entry.Value)!;
            Assert.Equal(0, decoder.DecodeFailures);
            Assert.True(decoder.SeekCount <= 3, $"Expected <= 3 seeks for independent per-clip decoder, got {decoder.SeekCount}");
        }
    }

    [Fact]
    public async Task PreviewTransition_ImageToVideo_AndVideoToVideo_BlendAllTypesDistinctly()
    {
        var binaries = FfmpegLocator.Resolve();
        string imgPath = Path.Combine(_tempDir, "green.png");
        string vidPath = Path.Combine(_tempDir, "blue.mp4");

        using (var img = new SKBitmap(960, 540, SKColorType.Bgra8888, SKAlphaType.Premul))
        {
            using (var c = new SKCanvas(img)) c.Clear(new SKColor(20, 210, 40));
            using var encoded = SKImage.FromBitmap(img).Encode(SKEncodedImageFormat.Png, 100)!;
            using var fs = File.Create(imgPath);
            encoded.SaveTo(fs);
        }

        var gen = await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=#2040E0:s=960x540:r=30:d=4", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-y", vidPath],
            CancellationToken.None, TimeSpan.FromSeconds(25));
        Assert.Equal(0, gen.ExitCode);

        string redVidPath = Path.Combine(_tempDir, "red.mp4");
        var genRed = await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=#E02020:s=960x540:r=30:d=4", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-y", redVidPath],
            CancellationToken.None, TimeSpan.FromSeconds(25));
        Assert.Equal(0, genRed.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "preview_tr_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var ffprobe = new FfprobeService(binaries.FfprobePath);
        var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);

        var imgAsset = new MediaAsset(Guid.NewGuid(), MediaKind.Image, imgPath, "img-green", TimeCode.Zero, Rational.Fps30, 960, 540, 0, "bt709", HasAudio: false);
        var vidAsset = (await ffprobe.ProbeAsync(vidPath)).Asset;
        var redVidAsset = (await ffprobe.ProbeAsync(redVidPath)).Asset;
        Assert.True((await MediaJobs.RunProxyTranscodeAsync(binaries.FfmpegPath, vidAsset, Rational.Fps30, cachePaths, hwProbe, false, new JobExecutionContext(0, _ => { }, CancellationToken.None))).Succeeded);
        Assert.True((await MediaJobs.RunProxyTranscodeAsync(binaries.FfmpegPath, redVidAsset, Rational.Fps30, cachePaths, hwProbe, false, new JobExecutionContext(0, _ => { }, CancellationToken.None))).Succeeded);

        var doc = TimelineDocument.CreateDefault();
        doc = new AddAssetCommand(imgAsset).Apply(doc);
        doc = new AddAssetCommand(vidAsset).Apply(doc);
        doc = new AddAssetCommand(redVidAsset).Apply(doc);
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video);
        var fps = doc.Settings.Fps;

        var imgClipId = Guid.NewGuid();
        var vidClipId = Guid.NewGuid();
        doc = new AddClipCommand(new Clip(imgClipId, imgAsset.Id, v1.Id, TimeCode.Zero, TimeCode.FromFrames(60, fps), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        doc = new AddClipCommand(new Clip(vidClipId, vidAsset.Id, v1.Id, TimeCode.Zero, vidAsset.Duration, TimeCode.FromFrames(60, fps), 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);

        var trId = Guid.NewGuid();
        var tr = new Transition(trId, v1.Id, imgClipId, vidClipId, TransitionType.CrossFade, TimeCode.FromFrames(15, fps));
        doc = TransitionHandles.BuildAddTransitionWithAutoHandles(doc, v1, doc.Clips[0], doc.Clips[1], tr).Bind(doc).Apply(doc);

        long snapVer = 1;
        using var output = new NinjaVideo.Audio.MiniaudioOutput(useNullDevice: true);
        var clock = new NinjaVideo.Audio.MasterClock(output);
        using var readers = new NinjaVideo.Audio.AudioReaderCache(cachePaths);
        var mixer = new NinjaVideo.Audio.AudioMixer(readers);
        using var feeder = new NinjaVideo.Audio.AudioFeeder(output, mixer, () => new TimelineSnapshot(Volatile.Read(ref snapVer), doc));
        using var pool = new GlobalFramePool();
        using var resolver = new PreviewFrameResolver(pool, cachePaths);
        using var compositor = new Compositor();
        using var controller = new PlaybackController(output, clock, feeder, resolver, compositor, () => new TimelineSnapshot(Volatile.Read(ref snapVer), doc));

        async Task<SKColor> CapturePixelAt(Guid transitionId, TransitionType type, int px, int py)
        {
            doc = new SetTransitionCommand(transitionId, type, TimeCode.FromFrames(15, fps)).Bind(doc).Apply(doc);
            Interlocked.Increment(ref snapVer);
            controller.NotifySnapshotChanged();
            SKColor c = SKColors.Transparent;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(30);
                controller.WithFrontBitmap(bmp => c = bmp.GetPixel(px, py));
                if (type == TransitionType.CrossFade && (c.Green > 40 || c.Red > 40) && c.Blue > 40) break;
                if (type == TransitionType.WipeLeft && c.Blue > 120) break;
            }
            return c;
        }

        // Part A: Image (Green) -> Video (Blue) via scratch blend path
        controller.Seek(TimeCode.FromFrames(60, fps));
        var cfMid = await CapturePixelAt(trId, TransitionType.CrossFade, 480, 270);
        Assert.True(cfMid.Green > 40 && cfMid.Blue > 40, $"Image->Video CrossFade midpoint should mix green & blue, got {cfMid}");

        await CapturePixelAt(trId, TransitionType.WipeLeft, 100, 270);
        SKColor wlLeft = default, wlRight = default;
        controller.WithFrontBitmap(bmp => { wlLeft = bmp.GetPixel(100, 270); wlRight = bmp.GetPixel(800, 270); });
        Assert.True(wlLeft.Blue > 120 && wlLeft.Green < 80, $"Image->Video WipeLeft x=100 should be blue, got {wlLeft}");
        Assert.True(wlRight.Green > 120 && wlRight.Blue < 80, $"Image->Video WipeLeft x=800 should be green, got {wlRight}");

        // Part B: Video (Red) -> Video (Blue) via direct PinnedBuffer SIMD blend path
        var redClipId = Guid.NewGuid();
        var vid1End = doc.Clips.First(c => c.Id == vidClipId).TrackEnd;
        doc = new AddClipCommand(new Clip(redClipId, redVidAsset.Id, v1.Id, TimeCode.Zero, redVidAsset.Duration, vid1End, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        // Swap order on cut or test Blue -> Red cleanly: Blue is left, Red is right
        var tr2Id = Guid.NewGuid();
        var tr2 = new Transition(tr2Id, v1.Id, vidClipId, redClipId, TransitionType.CrossFade, TimeCode.FromFrames(15, fps));
        doc = TransitionHandles.BuildAddTransitionWithAutoHandles(doc, v1, doc.Clips.First(c => c.Id == vidClipId), doc.Clips.First(c => c.Id == redClipId), tr2).Bind(doc).Apply(doc);
        Interlocked.Increment(ref snapVer);

        var cut2 = doc.Clips.First(c => c.Id == redClipId).TrackStart;
        controller.Seek(cut2);

        SKColor cf2 = SKColors.Transparent;
        var d2 = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < d2)
        {
            await Task.Delay(30);
            controller.WithFrontBitmap(bmp => cf2 = bmp.GetPixel(480, 270));
            if (cf2.Red > 40 && cf2.Blue > 40) break;
        }
        Assert.True(cf2.Red > 40 && cf2.Blue > 40, $"Video->Video CrossFade midpoint should mix blue & red, got {cf2}");

        doc = new SetTransitionCommand(tr2Id, TransitionType.WipeLeft, TimeCode.FromFrames(15, fps)).Bind(doc).Apply(doc);
        Interlocked.Increment(ref snapVer);
        controller.NotifySnapshotChanged();
        SKColor w2L = default, w2R = default;
        var d3 = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < d3)
        {
            await Task.Delay(30);
            controller.WithFrontBitmap(bmp => { w2L = bmp.GetPixel(100, 270); w2R = bmp.GetPixel(800, 270); });
            if (w2L.Red > 120 && w2R.Blue > 120) break;
        }
        Assert.True(w2L.Red > 120 && w2L.Blue < 80, $"Video->Video WipeLeft x=100 should be red right clip, got {w2L}");
        Assert.True(w2R.Blue > 120 && w2R.Red < 80, $"Video->Video WipeLeft x=800 should be blue left clip, got {w2R}");
    }

    [Fact]
    public async Task Playback_ScrubForwardAndBackwardWhilePlaying_ResumesFreshVideoWithin250ms()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "scrub_test_45s.mp4");
        var gen = await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=960x540:r=60:d=45", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-y", src],
            CancellationToken.None, TimeSpan.FromSeconds(60));
        Assert.Equal(0, gen.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "scrub_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var ffprobe = new FfprobeService(binaries.FfprobePath);
        var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);
        var hwInfo = await hwProbe.ProbeAsync();

        var asset = (await ffprobe.ProbeAsync(src)).Asset;
        Assert.True((await MediaJobs.RunProxyTranscodeAsync(binaries.FfmpegPath, asset, Rational.Fps60, cachePaths, hwProbe, false, new JobExecutionContext(0, _ => { }, CancellationToken.None))).Succeeded);

        var doc = TimelineDocument.CreateDefault() with { Settings = new ProjectSettings(Rational.Fps60, 1920, 1080, 48000) };
        doc = new AddAssetCommand(asset).Apply(doc);
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video);
        doc = new AddClipCommand(new Clip(Guid.NewGuid(), asset.Id, v1.Id, TimeCode.Zero, asset.Duration, TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        var snap = new TimelineSnapshot(1, doc);

        using var output = new NinjaVideo.Audio.MiniaudioOutput(useNullDevice: false);
        var clock = new NinjaVideo.Audio.MasterClock(output);
        using var readers = new NinjaVideo.Audio.AudioReaderCache(cachePaths);
        var mixer = new NinjaVideo.Audio.AudioMixer(readers);
        using var feeder = new NinjaVideo.Audio.AudioFeeder(output, mixer, () => snap);
        output.CalibrateLatency();
        using var pool = new GlobalFramePool();
        using var resolver = new PreviewFrameResolver(pool, cachePaths);
        using var compositor = new Compositor();
        using var controller = new PlaybackController(output, clock, feeder, resolver, compositor, () => snap);

        long frameEvents = 0;
        controller.FrameReady += _ => Interlocked.Increment(ref frameEvents);

        controller.Play();
        await Task.Delay(500);

        // Simulate realistic 1.5s continuous 120Hz mouse drag forward & backward across [2s .. 40s] -> release at 14.0s
        controller.BeginScrub();
        for (int step = 0; step < 180; step++)
        {
            double phase = step / 180.0;
            double t = step < 175
                ? (2.0 + 38.0 * (0.5 - 0.5 * Math.Cos(phase * Math.PI * 5.0)))
                : 14.0;
            controller.ScrubTo(TimeCode.FromSeconds(t));
            await Task.Delay(8);
        }
        controller.EndScrub();

        long eventsBefore = Interlocked.Read(ref frameEvents);
        var distinctHashes = new HashSet<string>();
        int maxConsecutiveSame = 0;
        int curSame = 0;
        string? prevHash = null;
        double clockStart = clock.NowSeconds;

        for (int i = 0; i < 65; i++) // 65 * 30ms = 1.95s
        {
            await Task.Delay(30);
            if (output.IsNullDevice)
                output.PumpFrames(NinjaVideo.Audio.MiniaudioOutput.DefaultSampleRate * 30 / 1000, Span<float>.Empty);
            string h = "";
            controller.WithFrontBitmap(bmp => h = HashBitmap(bmp));
            if (!string.IsNullOrEmpty(h))
            {
                distinctHashes.Add(h);
                if (h == prevHash) { curSame++; maxConsecutiveSame = Math.Max(maxConsecutiveSame, curSame); }
                else { curSame = 0; prevHash = h; }
            }
        }

        double clockEnd = clock.NowSeconds;
        long eventsDuring = Interlocked.Read(ref frameEvents) - eventsBefore;
        Assert.True(distinctHashes.Count >= 30, $"Expected >= 30 distinct frames after 120Hz drag (nullAudio={output.IsNullDevice}, hw={hwInfo.HasHardware}, clock={clockStart:F2}->{clockEnd:F2}), got {distinctHashes.Count}, events={eventsDuring}, maxSame={maxConsecutiveSame}");
        Assert.True(maxConsecutiveSame <= 8, $"Expected max <= 8 consecutive identical 30ms samples (~240ms), got {maxConsecutiveSame} (~{maxConsecutiveSame * 30}ms freeze), clock={clockStart:F2}->{clockEnd:F2}");
    }

    [Fact]
    public void Compositor_VideoAndImageFades_ModulateOpacityToBlackAndAcrossTracks()
    {
        var baseVideoAsset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Video, "/bg.mp4", "bg-1",
            TimeCode.FromSeconds(4), Rational.Fps30, 160, 90, 0, "bt709");
        var overlayImageAsset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Image, "/logo.png", "img-1",
            TimeCode.FromSeconds(4), Rational.Fps30, 160, 90, 0, "bt709");

        var doc0 = TimelineDocument.CreateDefault();
        var v1Track = doc0.Tracks.First(t => t.Kind == TrackKind.Video);
        var v2Track = new Track(Guid.NewGuid(), TrackKind.Video, "V2", 1.0, false, false, 72);

        // V1: bright white video clip fading in over 1.0 s and fading out over 1.0 s
        var v1Clip = new Clip(
            Guid.NewGuid(), baseVideoAsset.Id, v1Track.Id,
            TimeCode.Zero, TimeCode.FromSeconds(4), TimeCode.Zero,
            1.0, TimeCode.FromSeconds(1.0), TimeCode.FromSeconds(1.0), false);

        // V2: solid red image overlay fading in over 0.5 s starting at 1.5 s, fading out over 0.5 s at 2.5..3.0 s
        var v2Clip = new Clip(
            Guid.NewGuid(), overlayImageAsset.Id, v2Track.Id,
            TimeCode.Zero, TimeCode.FromSeconds(1.5), TimeCode.FromSeconds(1.5),
            1.0, TimeCode.FromSeconds(0.5), TimeCode.FromSeconds(0.5), false);

        var doc = doc0 with
        {
            Tracks = doc0.Tracks.Add(v2Track),
            Assets = [baseVideoAsset, overlayImageAsset],
            Clips = [v1Clip, v2Clip]
        };
        var snap = new TimelineSnapshot(1, doc);

        using var whiteBmp = new SKBitmap(160, 90, SKColorType.Bgra8888, SKAlphaType.Premul);
        whiteBmp.Erase(new SKColor(200, 200, 200, 255));
        using var blueBmp = new SKBitmap(160, 90, SKColorType.Bgra8888, SKAlphaType.Premul);
        blueBmp.Erase(new SKColor(0, 80, 220, 255));

        var resolver = new StubBitmapResolver(new Dictionary<Guid, SKBitmap>
        {
            [baseVideoAsset.Id] = whiteBmp,
            [overlayImageAsset.Id] = blueBmp
        });

        using var compositor = new Compositor();
        using var target = new SKBitmap(160, 90, SKColorType.Bgra8888, SKAlphaType.Premul);

        // 1. Video start (0.0 s): faded completely to black
        compositor.Render(snap, TimeCode.Zero, target, resolver);
        var p0 = target.GetPixel(80, 45);
        Assert.Equal(0, p0.Red);
        Assert.Equal(0, p0.Green);
        Assert.Equal(0, p0.Blue);

        // 2. Video fade-in midpoint (0.5 s): ~50% of 200
        compositor.Render(snap, TimeCode.FromSeconds(0.5), target, resolver);
        var pMidIn = target.GetPixel(80, 45);
        Assert.InRange(pMidIn.Red, 90, 110);

        // 3. Video full opacity, before V2 starts (1.2 s)
        compositor.Render(snap, TimeCode.FromSeconds(1.2), target, resolver);
        var pFull = target.GetPixel(80, 45);
        Assert.Equal(200, pFull.Red);
        Assert.Equal(200, pFull.Green);

        // 4. Image overlay V2 start (1.5 s): alpha 0 -> V1 shows cleanly
        compositor.Render(snap, TimeCode.FromSeconds(1.5), target, resolver);
        var pImgStart = target.GetPixel(80, 45);
        Assert.InRange(pImgStart.Red, 195, 205);

        // 5. Image overlay V2 full (2.2 s): pure blue overlay (0, 80, 220)
        compositor.Render(snap, TimeCode.FromSeconds(2.2), target, resolver);
        var pImgFull = target.GetPixel(80, 45);
        Assert.InRange(pImgFull.Red, 0, 5);
        Assert.InRange(pImgFull.Blue, 215, 225);

        // 6. Video fade-out midpoint (3.5 s, V2 has already ended): ~50% of 200
        compositor.Render(snap, TimeCode.FromSeconds(3.5), target, resolver);
        var pVidOut = target.GetPixel(80, 45);
        Assert.InRange(pVidOut.Red, 90, 110);
    }

    [Fact]
    public void Compositor_TransformFitFillScaleOffsetRotationOpacity_RendersIdenticallyAcrossPreviewAndExportScale()
    {
        var portraitAsset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Video, "/phone_9x16.mp4", "phone-1",
            TimeCode.FromSeconds(4), Rational.Fps30, 90, 160, 0, "bt709");

        var doc0 = TimelineDocument.CreateDefault();
        var v1 = doc0.Tracks.First(t => t.Kind == TrackKind.Video);
        var clipFit = new Clip(
            Guid.NewGuid(), portraitAsset.Id, v1.Id,
            TimeCode.Zero, TimeCode.FromSeconds(3), TimeCode.Zero,
            1.0, TimeCode.Zero, TimeCode.Zero, false);

        using var portraitBmp = new SKBitmap(90, 160, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(portraitBmp))
        {
            c.DrawRect(new SKRect(0, 0, 90, 80), new SKPaint { Color = new SKColor(220, 40, 40, 255) });
            c.DrawRect(new SKRect(0, 80, 90, 160), new SKPaint { Color = new SKColor(40, 220, 40, 255) });
        }

        var resolver = new StubBitmapResolver(new Dictionary<Guid, SKBitmap> { [portraitAsset.Id] = portraitBmp });
        using var compositor = new Compositor();
        using var preview = new SKBitmap(320, 180, SKColorType.Bgra8888, SKAlphaType.Premul);

        // 1. Default Fit (letterbox): 9:16 inside 16:9 has black bars on left/right
        var fitDoc = doc0 with { Assets = [portraitAsset], Clips = [clipFit] };
        compositor.Render(new TimelineSnapshot(1, fitDoc), TimeCode.FromSeconds(0.5), preview, resolver);
        Assert.Equal(SKColors.Black, preview.GetPixel(10, 90));
        Assert.InRange(preview.GetPixel(160, 45).Red, 210, 230);

        // 2. Fill / Crop to frame: covers full 320x180 with zero black pillarbox bars
        var clipFill = clipFit with { FillFrame = true };
        var fillDoc = doc0 with { Assets = [portraitAsset], Clips = [clipFill] };
        compositor.Render(new TimelineSnapshot(2, fillDoc), TimeCode.FromSeconds(0.5), preview, resolver);
        Assert.InRange(preview.GetPixel(10, 45).Red, 210, 230);
        Assert.InRange(preview.GetPixel(310, 45).Red, 210, 230);
        Assert.InRange(preview.GetPixel(10, 135).Green, 210, 230);

        // 3. Rotation +90 deg: top-red half rotates to the right side, bottom-green rotates to the left side
        var clipRot = clipFit with { RotationDegrees = 90.0 };
        var rotDoc = doc0 with { Assets = [portraitAsset], Clips = [clipRot] };
        compositor.Render(new TimelineSnapshot(3, rotDoc), TimeCode.FromSeconds(0.5), preview, resolver);
        Assert.InRange(preview.GetPixel(200, 90).Red, 210, 230);
        Assert.InRange(preview.GetPixel(120, 90).Green, 210, 230);

        // 4. Opacity 0.5 + OffsetX scales identically across 320x180 preview and 640x360 export
        var clipMoved = clipFit with { Scale = 0.5, OffsetX = 480.0, Opacity = 0.5 };
        var movedDoc = doc0 with { Assets = [portraitAsset], Clips = [clipMoved] };
        compositor.Render(new TimelineSnapshot(4, movedDoc), TimeCode.FromSeconds(0.5), preview, resolver);
        // OffsetX = 480 out of 1920 -> shifted +25% right (+80 px on 320 wide -> center x = 240, y = 90)
        var pMovedPreview = preview.GetPixel(240, 75);
        Assert.InRange(pMovedPreview.Red, 100, 120); // 220 * 0.5

        using var export = new SKBitmap(640, 360, SKColorType.Bgra8888, SKAlphaType.Premul);
        compositor.Render(new TimelineSnapshot(4, movedDoc), TimeCode.FromSeconds(0.5), export, resolver);
        var pMovedExport = export.GetPixel(480, 150);
        Assert.InRange(pMovedExport.Red, 100, 120);
        Assert.Equal(SKColors.Black, export.GetPixel(160, 180));
    }

    [Fact]
    public async Task OfflineAudioRenderer_DirectZeroCacheRangeExport_MixesTrimmedSliceWithoutCreatingCacheWav()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "range_audio_4s.mp4");
        var genRes = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=320x180:r=30:d=4",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=4",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "128k",
                "-y", src
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(25));
        Assert.Equal(0, genRes.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "range_audio_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var asset = (await new FfprobeService(binaries.FfprobePath).ProbeAsync(src)).Asset;
        var doc0 = TimelineDocument.CreateDefault();
        var v1 = doc0.Tracks.First(t => t.Kind == TrackKind.Video);
        var clip = new Clip(
            Guid.NewGuid(), asset.Id, v1.Id,
            TimeCode.Zero, TimeCode.FromSeconds(4), TimeCode.Zero,
            1.0, TimeCode.Zero, TimeCode.Zero, false);
        var snap = new TimelineSnapshot(1, doc0 with { Assets = [asset], Clips = [clip] });

        string outWav = Path.Combine(_tempDir, "out_slice.wav");
        await OfflineAudioRenderer.RenderToWavAsync(
            snap,
            totalVideoFrames: 30,
            presetFps: Rational.Fps30,
            cachePaths,
            binaries.FfmpegPath,
            outWav,
            rangeStartSeconds: 2.0);

        Assert.True(File.Exists(outWav));
        Assert.False(File.Exists(cachePaths.GetAudioCachePath(AssetFingerprint.GetCacheId(asset.Fingerprint))));

        using var wav = AudioWaveReader.Open(outWav);
        Assert.Equal(48000L, wav.TotalFrames);
        short[] samples = new short[4096 * 2];
        int read = wav.ReadFramesInt16(0, samples);
        Assert.True(read > 0);
        int maxAbs = samples.Max(s => Math.Abs((int)s));
        Assert.True(maxAbs > 2000, $"Expected non-silent trimmed audio output, maxAbs={maxAbs}");
    }

    [Fact]
    public void Compositor_ClipSpeed_ScalesSourceFrameTime_SlowAndFast()
    {
        var red = new SKBitmap(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul);
        var green = new SKBitmap(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(red)) c.Clear(new SKColor(220, 20, 20, 255));
        using (var c = new SKCanvas(green)) c.Clear(new SKColor(20, 220, 20, 255));

        try
        {
            var doc0 = TimelineDocument.CreateDefault();
            var v1 = doc0.Tracks.First(t => t.Kind == TrackKind.Video);
            var asset = new MediaAsset(
                Guid.NewGuid(), MediaKind.Video, "speed_test.mp4", "fp-speed",
                TimeCode.FromSeconds(10), Rational.Fps30, 1920, 1080, 0, "bt709", HasAudio: false);

            var resolver = new ThresholdSourceTimeResolver(red, green, TimeCode.FromSeconds(1.5));
            var compositor = new Compositor();
            using var canvas = new SKBitmap(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul);

            // 0.25x slow-mo: t=2.0s maps to sourceTime=0.5s -> Red
            var slowClip = new Clip(
                Guid.NewGuid(), asset.Id, v1.Id,
                TimeCode.Zero, TimeCode.FromSeconds(16), TimeCode.Zero,
                1.0, TimeCode.Zero, TimeCode.Zero, false, Speed: 0.25);
            var slowDoc = doc0 with { Assets = [asset], Clips = [slowClip] };
            compositor.Render(new TimelineSnapshot(1, slowDoc), TimeCode.FromSeconds(2.0), canvas, resolver);
            Assert.True(canvas.GetPixel(32, 32).Red > 200);

            // 4.0x fast-forward: t=0.75s maps to sourceTime=3.0s -> Green
            var fastClip = slowClip with { Length = TimeCode.FromSeconds(2), Speed = 4.0 };
            var fastDoc = doc0 with { Assets = [asset], Clips = [fastClip] };
            compositor.Render(new TimelineSnapshot(2, fastDoc), TimeCode.FromSeconds(0.75), canvas, resolver);
            Assert.True(canvas.GetPixel(32, 32).Green > 200);
        }
        finally
        {
            red.Dispose();
            green.Dispose();
        }
    }

    [Fact]
    public async Task OfflineAudioRenderer_RetimedClips_ExtremeSlowAndFast_AppliesAtempoFilter()
    {
        Assert.Equal("atempo=0.5,atempo=0.5,atempo=0.5,atempo=0.5,atempo=0.5,atempo=0.640000", MediaJobs.BuildAtempoFilter(0.02));
        Assert.Equal("atempo=50.000000", MediaJobs.BuildAtempoFilter(50.0));
        Assert.Null(MediaJobs.BuildAtempoFilter(1.0));

        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "retime_audio_2s.mp4");
        var genRes = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=320x180:r=30:d=2",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "128k",
                "-y", src
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(25));
        Assert.Equal(0, genRes.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "retime_audio_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var asset = (await new FfprobeService(binaries.FfprobePath).ProbeAsync(src)).Asset;
        var doc0 = TimelineDocument.CreateDefault();
        var v1 = doc0.Tracks.First(t => t.Kind == TrackKind.Video);

        // Clip 1: 0.25x slow-mo using 0.5s source -> 2.0s output (at 0..2s)
        var slowClip = new Clip(
            Guid.NewGuid(), asset.Id, v1.Id,
            TimeCode.Zero, TimeCode.FromSeconds(2), TimeCode.Zero,
            1.0, TimeCode.Zero, TimeCode.Zero, false, Speed: 0.25);

        // Clip 2: 8x timelapse using 2.0s source -> 0.25s output (at 2..2.25s)
        var fastClip = new Clip(
            Guid.NewGuid(), asset.Id, v1.Id,
            TimeCode.Zero, TimeCode.FromFrames(8, Rational.Fps30), TimeCode.FromSeconds(2),
            1.0, TimeCode.Zero, TimeCode.Zero, false, Speed: 8.0);

        var snap = new TimelineSnapshot(1, doc0 with { Assets = [asset], Clips = [slowClip, fastClip] });
        string outWav = Path.Combine(_tempDir, "retimed_export.wav");
        await OfflineAudioRenderer.RenderToWavAsync(
            snap,
            totalVideoFrames: 68,
            presetFps: Rational.Fps30,
            cachePaths,
            binaries.FfmpegPath,
            outWav);

        using var wav = AudioWaveReader.Open(outWav);
        short[] slowSamples = new short[4096 * 2];
        int readSlow = wav.ReadFramesInt16(4800, slowSamples);
        Assert.True(readSlow > 0);
        Assert.True(slowSamples.Max(s => Math.Abs((int)s)) > 1000, "Expected non-silent slow-mo audio output.");

        // Check fast-forward region around 2.1s -> sample 100800
        short[] fastSamples = new short[2048 * 2];
        int readFast = wav.ReadFramesInt16(48000 * 2 + 1200, fastSamples);
        Assert.True(readFast > 0);
        Assert.True(fastSamples.Max(s => Math.Abs((int)s)) > 1000, "Expected non-silent fast-forward audio output.");

        // Verify AudioMixer real-time mode resamples 2x and mutes extreme 0.05x
        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string cachedWav = cachePaths.GetAudioCachePath(cacheId);
        WriteTestWav(cachedWav, 48000, 2, 2.0, 440.0);
        using var rtReaders = new AudioReaderCache(cachePaths);
        var mixer = new AudioMixer(rtReaders);
        float[] rtBuf = new float[AudioMixer.SubBlockFrames * AudioMixer.Channels];

        var rtSlowExtreme = new TimelineSnapshot(2, doc0 with { Assets = [asset], Clips = [slowClip with { Speed = 0.05, Length = TimeCode.FromSeconds(10) }] });
        mixer.Mix(rtSlowExtreme, 0.5, AudioMixer.SubBlockFrames, rtBuf, MixMode.Realtime);
        Assert.Equal(0f, rtBuf.Max(Math.Abs));

        var rtFastWithinBand = new TimelineSnapshot(3, doc0 with { Assets = [asset], Clips = [slowClip with { Speed = 2.0, Length = TimeCode.FromSeconds(1) }] });
        mixer.Mix(rtFastWithinBand, 0.25, AudioMixer.SubBlockFrames, rtBuf, MixMode.Realtime);
        Assert.True(rtBuf.Max(Math.Abs) > 0.05f);
    }

    private sealed class ThresholdSourceTimeResolver : IFrameResolver
    {
        private readonly SKBitmap _before;
        private readonly SKBitmap _after;
        private readonly TimeCode _threshold;
        public ThresholdSourceTimeResolver(SKBitmap before, SKBitmap after, TimeCode threshold)
        {
            _before = before;
            _after = after;
            _threshold = threshold;
        }
        public ResolvedFrame ResolveVideoFrame(MediaAsset asset, TimeCode sourceTime, long snapshotVersion, bool allowStale) =>
            new(sourceTime < _threshold ? _before : _after);
    }

    private sealed class StubBitmapResolver : IFrameResolver
    {
        private readonly Dictionary<Guid, SKBitmap> _bitmaps;
        public StubBitmapResolver(Dictionary<Guid, SKBitmap> bitmaps) => _bitmaps = bitmaps;
        public ResolvedFrame ResolveVideoFrame(MediaAsset asset, TimeCode sourceTime, long snapshotVersion, bool allowStale) =>
            _bitmaps.TryGetValue(asset.Id, out var bmp) ? new ResolvedFrame(bmp) : default;
    }

    private static string HashBitmap(SKBitmap bmp)
    {
        byte[] bytes = bmp.Bytes;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    private static void WriteTestWav(string path, int sampleRate, int channels, double durationSeconds, double frequencyHz)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        int totalFrames = (int)(sampleRate * durationSeconds);
        int dataBytes = totalFrames * channels * 2;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        Span<byte> hdr = stackalloc byte[44];
        "RIFF"u8.CopyTo(hdr[0..4]);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(hdr[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(hdr[16..20], 16);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], 1);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], (short)channels);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(hdr[24..28], sampleRate);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(hdr[28..32], sampleRate * channels * 2);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(hdr[32..34], (short)(channels * 2));
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], 16);
        "data"u8.CopyTo(hdr[36..40]);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(hdr[40..44], dataBytes);
        fs.Write(hdr);

        byte[] buf = new byte[4096 * channels * 2];
        int frame = 0;
        while (frame < totalFrames)
        {
            int batch = Math.Min(4096, totalFrames - frame);
            for (int i = 0; i < batch; i++)
            {
                short s = (short)(Math.Sin(2.0 * Math.PI * frequencyHz * (frame + i) / sampleRate) * 16000);
                for (int c = 0; c < channels; c++)
                    System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan((i * channels + c) * 2, 2), s);
            }
            fs.Write(buf, 0, batch * channels * 2);
            frame += batch;
        }
    }
}
