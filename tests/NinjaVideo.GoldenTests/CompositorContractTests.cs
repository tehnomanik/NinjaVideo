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
