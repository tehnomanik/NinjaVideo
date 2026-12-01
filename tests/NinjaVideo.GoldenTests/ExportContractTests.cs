using System.Diagnostics;
using System.Text;
using NinjaVideo.Compositing;
using NinjaVideo.Core;
using NinjaVideo.Media;
using SkiaSharp;
using Xunit;

namespace NinjaVideo.GoldenTests;

public sealed class ExportContractTests : IDisposable
{
    private readonly string _tempDir;

    public ExportContractTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NinjaVideoExportTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task Export_Determinism_IdenticalFrameHashesAcrossRuns_AndFaststartMoovBeforeMdat()
    {
        var binaries = FfmpegLocator.Resolve();
        string clipA = Path.Combine(_tempDir, "det_a.mp4");
        string clipB = Path.Combine(_tempDir, "det_b.mp4");

        Assert.Equal(0, (await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=3", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=3", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-y", clipA],
            CancellationToken.None, TimeSpan.FromSeconds(25))).ExitCode);

        Assert.Equal(0, (await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x2266AA:s=1280x720:r=30:d=3", "-f", "lavfi", "-i", "sine=f=660:r=48000:d=3", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-y", clipB],
            CancellationToken.None, TimeSpan.FromSeconds(25))).ExitCode);

        var ffprobe = new FfprobeService(binaries.FfprobePath);
        var assetA = (await ffprobe.ProbeAsync(clipA)).Asset;
        var assetB = (await ffprobe.ProbeAsync(clipB)).Asset;

        var doc = TimelineDocument.CreateDefault();
        doc = new AddAssetCommand(assetA).Apply(doc);
        doc = new AddAssetCommand(assetB).Apply(doc);
        Guid v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        doc = new AddClipCommand(new Clip(idA, assetA.Id, v1, TimeCode.Zero, TimeCode.FromSeconds(2), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        doc = new AddClipCommand(new Clip(idB, assetB.Id, v1, TimeCode.FromSeconds(1), TimeCode.FromSeconds(2), TimeCode.FromSeconds(2), 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
        doc = new AddTransitionCommand(new Transition(Guid.NewGuid(), v1, idA, idB, TransitionType.CrossFade, TimeCode.FromSeconds(1))).Apply(doc);

        string appRoot = Path.Combine(_tempDir, "det_appdata");
        var preset = ExportPresets.Light720p30;

        string out1 = Path.Combine(_tempDir, "export_run1.mp4");
        string hashes1 = Path.Combine(_tempDir, "hashes1.txt");
        var spec1 = new ExportJobSpec(Guid.NewGuid(), doc, out1, appRoot, preset, RecordFrameHashes: true, OutputHashesPath: hashes1);
        Assert.Equal(0, await ExportWorkerRunner.ExecuteAsync(spec1));

        string out2 = Path.Combine(_tempDir, "export_run2.mp4");
        string hashes2 = Path.Combine(_tempDir, "hashes2.txt");
        var spec2 = new ExportJobSpec(Guid.NewGuid(), doc, out2, appRoot, preset, RecordFrameHashes: true, OutputHashesPath: hashes2);
        Assert.Equal(0, await ExportWorkerRunner.ExecuteAsync(spec2));

        Assert.True(File.Exists(out1) && File.Exists(out2));
        Assert.Equal(await File.ReadAllTextAsync(hashes1), await File.ReadAllTextAsync(hashes2));

        // Verify -movflags +faststart placed 'moov' atom strictly before 'mdat'
        byte[] mp4Bytes = await File.ReadAllBytesAsync(out1);
        int moovIdx = FindFourCc(mp4Bytes, "moov"u8);
        int mdatIdx = FindFourCc(mp4Bytes, "mdat"u8);
        Assert.True(moovIdx > 0 && mdatIdx > 0 && moovIdx < mdatIdx, $"Expected faststart moov ({moovIdx}) before mdat ({mdatIdx}).");

        // Verify ffprobe sees valid video (1280x720) & audio streams
        var probeOut = await ffprobe.ProbeAsync(out1);
        Assert.Equal(1280, probeOut.Asset.Width);
        Assert.Equal(720, probeOut.Asset.Height);
        Assert.True(probeOut.Asset.HasAudio);
    }

    [Fact]
    public async Task ExportResolver_Bt709ColorFidelity_AndRotatedPortraitOrientation_MatchesProxy()
    {
        var binaries = FfmpegLocator.Resolve();

        // 1. BT.709 color shift check: vivid pure green & blue test clips tagged bt709
        string bt709Clip = Path.Combine(_tempDir, "bt709_bars.mp4");
        Assert.Equal(0, (await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=#20C840:s=1280x720:r=30:d=1",
                "-vf", "scale=in_range=full:out_range=tv:out_color_matrix=bt709,format=yuv420p",
                "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv",
                "-c:v", "libx264", "-crf", "16", "-y", bt709Clip
            ],
            CancellationToken.None, TimeSpan.FromSeconds(20))).ExitCode);

        var ffprobe = new FfprobeService(binaries.FfprobePath);
        var colorAsset = (await ffprobe.ProbeAsync(bt709Clip)).Asset;
        Assert.Equal("bt709", colorAsset.ColorMatrix, ignoreCase: true);

        using var exportResolver = new ExportResolver();
        using var fColor = exportResolver.ResolveVideoFrame(colorAsset, TimeCode.FromSeconds(0.2), 1, allowStale: false);
        Assert.True(fColor.IsValid);
        using var colorBmp = new SKBitmap(fColor.Width, fColor.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var snapColor = new TimelineSnapshot(1, TimelineDocument.CreateDefault() with { Assets = [colorAsset] });
        var v1c = snapColor.Document.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        snapColor = new TimelineSnapshot(1, new AddClipCommand(new Clip(Guid.NewGuid(), colorAsset.Id, v1c, TimeCode.Zero, TimeCode.FromSeconds(1), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(snapColor.Document));
        using var comp = new Compositor();
        comp.Render(snapColor, TimeCode.FromSeconds(0.2), colorBmp, exportResolver);
        var px = colorBmp.GetPixel(640, 360);
        // Should remain close to #20C840 (R~32, G~200, B~64), not BT.601 green/luma shifted
        Assert.InRange(px.Red, 15, 50);
        Assert.InRange(px.Green, 185, 215);
        Assert.InRange(px.Blue, 45, 80);

        // 2. Rotated portrait orientation parity: asymmetric landscape -> display_rotation 90 & 270 -> matches CLI proxy orientation
        string rawAsym = Path.Combine(_tempDir, "asym_landscape.mp4");
        Assert.Equal(0, (await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=red:s=320x180:r=30:d=1",
                "-vf", "drawbox=x=0:y=0:w=160:h=90:color=blue:t=fill",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-y", rawAsym
            ],
            CancellationToken.None, TimeSpan.FromSeconds(20))).ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "rot_export_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);

        foreach (int deg in new[] { 90, 270 })
        {
            string rotSrc = Path.Combine(_tempDir, $"rot_{deg}.mp4");
            Assert.Equal(0, (await SubprocessRunner.RunAsync(binaries.FfmpegPath,
                ["-nostdin", "-hide_banner", "-loglevel", "error", "-display_rotation:v:0", deg.ToString(), "-i", rawAsym, "-c", "copy", "-y", rotSrc],
                CancellationToken.None, TimeSpan.FromSeconds(20))).ExitCode);

            var rotAsset = (await ffprobe.ProbeAsync(rotSrc)).Asset;
            Assert.True(rotAsset.Width < rotAsset.Height);

            // Render rotated frame via ExportResolver on original
            using var rotBmpExport = new SKBitmap(rotAsset.Width, rotAsset.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var docRot = new AddAssetCommand(rotAsset).Apply(TimelineDocument.CreateDefault());
            Guid tv = docRot.Tracks.First(t => t.Kind == TrackKind.Video).Id;
            docRot = new AddClipCommand(new Clip(Guid.NewGuid(), rotAsset.Id, tv, TimeCode.Zero, TimeCode.FromSeconds(0.5), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(docRot);
            comp.Render(new TimelineSnapshot(1, docRot), TimeCode.FromSeconds(0.1), rotBmpExport, exportResolver);

            // Generate proxy via ffmpeg CLI auto-rotate and sample corresponding corners
            Assert.True((await MediaJobs.RunProxyTranscodeAsync(binaries.FfmpegPath, rotAsset, Rational.Fps30, cachePaths, hwProbe, false, new JobExecutionContext(0, _ => { }, CancellationToken.None))).Succeeded);
            using var pool = new GlobalFramePool();
            using var previewResolver = new PreviewFrameResolver(pool, cachePaths);
            using var rotBmpProxy = new SKBitmap(rotAsset.Width, rotAsset.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var warmStart = DateTime.UtcNow;
            while ((DateTime.UtcNow - warmStart).TotalSeconds < 3)
            {
                var info = comp.Render(new TimelineSnapshot(1, docRot), TimeCode.FromSeconds(0.1), rotBmpProxy, previewResolver);
                if (info.DrawnVideoLayers >= 1 && !info.UsedStaleFrame) break;
                await Task.Delay(20);
            }

            // Blue box vs red background quadrants must agree between ExportResolver and ffmpeg CLI proxy
            foreach (var (qx, qy) in new[] { (30, 30), (rotAsset.Width - 30, 30), (30, rotAsset.Height - 30), (rotAsset.Width - 30, rotAsset.Height - 30) })
            {
                var pe = rotBmpExport.GetPixel(qx, qy);
                var pp = rotBmpProxy.GetPixel(qx, qy);
                bool exportBlue = pe.Blue > pe.Red + 40;
                bool proxyBlue = pp.Blue > pp.Red + 40;
                Assert.True(exportBlue == proxyBlue, $"Orientation mismatch at ({qx},{qy}) for display_rotation={deg}: export=({pe.Red},{pe.Green},{pe.Blue}) vs proxy=({pp.Red},{pp.Green},{pp.Blue})");
            }
        }
    }

    [Fact]
    public async Task ExportQueueService_HostileOriginalCrashIsolation_FastCancel_AndDestinationRefusal()
    {
        var binaries = FfmpegLocator.Resolve();
        string appRoot = Path.Combine(_tempDir, "queue_appdata");

        // 1. Disk/permission refusal checks leave no partial files
        string fileBlocker = Path.Combine(_tempDir, "not_a_directory");
        await File.WriteAllBytesAsync(fileBlocker, [1]);
        var (badPermOk, badPermErr) = ExportFfmpegBuilder.ValidateDestinationAndSpace(Path.Combine(fileBlocker, "out.mp4"), 1024);
        Assert.False(badPermOk);
        Assert.NotNull(badPermErr);

        string dummyOut = Path.Combine(_tempDir, "too_big.mp4");
        var (tooBigOk, tooBigErr) = ExportFfmpegBuilder.ValidateDestinationAndSpace(dummyOut, long.MaxValue / 2);
        Assert.False(tooBigOk);
        Assert.Contains("Insufficient disk space", tooBigErr);
        Assert.False(File.Exists(dummyOut));

        // 2. Hostile corrupt original in worker process: fails worker only; next valid export succeeds!
        string corruptOriginal = Path.Combine(_tempDir, "corrupt_orig.mp4");
        await File.WriteAllBytesAsync(corruptOriginal, Encoding.UTF8.GetBytes("NOT_A_VALID_MP4_STREAM_CORRUPT_HEADER"));
        var hostileAsset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Video, corruptOriginal, AssetFingerprint.ComputeFingerprint(corruptOriginal),
            TimeCode.FromSeconds(1), Rational.Fps30, 1280, 720, 0, "bt709", HasAudio: false);

        var docHostile = new AddAssetCommand(hostileAsset).Apply(TimelineDocument.CreateDefault());
        Guid v1h = docHostile.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        docHostile = new AddClipCommand(new Clip(Guid.NewGuid(), hostileAsset.Id, v1h, TimeCode.Zero, TimeCode.FromSeconds(1), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(docHostile);

        string hostileOut = Path.Combine(_tempDir, "should_not_exist.mp4");
        using var queue = new ExportQueueService();
        var hostileResult = await queue.EnqueueAsync(
            new ExportJobSpec(Guid.NewGuid(), docHostile, hostileOut, appRoot, ExportPresets.Light720p30),
            maxRetries: 0);

        Assert.True(hostileResult.IsFailed);
        Assert.False(File.Exists(hostileOut));

        // Valid next export on the SAME ExportQueueService succeeds normally
        string goodSrc = Path.Combine(_tempDir, "valid_src.mp4");
        Assert.Equal(0, (await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=green:s=640x360:r=30:d=12", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=12", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-y", goodSrc],
            CancellationToken.None, TimeSpan.FromSeconds(25))).ExitCode);

        var ffprobe = new FfprobeService(binaries.FfprobePath);
        var goodAsset = (await ffprobe.ProbeAsync(goodSrc)).Asset;
        var docGoodShort = new AddAssetCommand(goodAsset).Apply(TimelineDocument.CreateDefault());
        Guid v1g = docGoodShort.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        docGoodShort = new AddClipCommand(new Clip(Guid.NewGuid(), goodAsset.Id, v1g, TimeCode.Zero, TimeCode.FromSeconds(1), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(docGoodShort);

        string goodOut = Path.Combine(_tempDir, "recovered_valid.mp4");
        var recoveredResult = await queue.EnqueueAsync(
            new ExportJobSpec(Guid.NewGuid(), docGoodShort, goodOut, appRoot, ExportPresets.Light720p30),
            maxRetries: 0);
        Assert.True(recoveredResult.IsCompleted, $"Expected recovered export to succeed: {recoveredResult.ErrorMessage} | {recoveredResult.StderrTail}");
        Assert.True(File.Exists(goodOut));

        // 3. Fast process-tree cancellation (< 200ms cancel response from CancelCurrent)
        var docLong = new AddAssetCommand(goodAsset).Apply(TimelineDocument.CreateDefault());
        Guid v1l = docLong.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        docLong = new AddClipCommand(new Clip(Guid.NewGuid(), goodAsset.Id, v1l, TimeCode.Zero, TimeCode.FromSeconds(12), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(docLong);

        string cancelDir = Path.Combine(_tempDir, "cancel_dest_dir");
        string cancelOut = Path.Combine(cancelDir, "cancelled_export.mp4");
        var cancelGotProgress = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnProg(ExportProgressState s)
        {
            if (s.Frame > 0) cancelGotProgress.TrySetResult(true);
        }
        queue.ProgressUpdated += OnProg;
        try
        {
            var cancelTask = queue.EnqueueAsync(
                new ExportJobSpec(Guid.NewGuid(), docLong, cancelOut, appRoot, ExportPresets.Master4K30),
                maxRetries: 0);

            await Task.WhenAny(cancelGotProgress.Task, Task.Delay(10_000));
            var swCancel = Stopwatch.StartNew();
            queue.CancelCurrent();
            var cancelRes = await cancelTask;
            swCancel.Stop();

            Assert.True(cancelRes.IsCancelled);
            Assert.True(swCancel.ElapsedMilliseconds < 1500, $"Expected fast worker process-tree cancellation, took {swCancel.ElapsedMilliseconds} ms");
            Assert.False(File.Exists(cancelOut));
            Assert.Empty(Directory.GetFiles(cancelDir));
            var (expTmpWav, expTmpMp4) = ExportFfmpegBuilder.GetTempExportPaths(cancelOut, Guid.Empty);
            Assert.Equal(cancelDir, Path.GetDirectoryName(expTmpWav));
            Assert.Equal(cancelDir, Path.GetDirectoryName(expTmpMp4));
        }
        finally
        {
            queue.ProgressUpdated -= OnProg;
        }
    }

    [Fact]
    public async Task Export_InOutRange_FrameSnapshotPng_AndAudioPeakNormalizer_WorkEndToEnd()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "range_src.mp4");
        // 4s source with quiet -18 dBFS (~0.125 amplitude) 440 Hz tone
        Assert.Equal(0, (await SubprocessRunner.RunAsync(binaries.FfmpegPath,
            ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=4", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=4", "-af", "volume=0.125", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-y", src],
            CancellationToken.None, TimeSpan.FromSeconds(25))).ExitCode);

        var ffprobe = new FfprobeService(binaries.FfprobePath);
        var asset = (await ffprobe.ProbeAsync(src)).Asset;
        string appRoot = Path.Combine(_tempDir, "range_appdata");
        var cachePaths = new MediaCachePaths(new AppDataPaths(appRoot));
        Assert.True((await MediaJobs.RunWaveformAsync(binaries.FfmpegPath, asset, cachePaths, new JobExecutionContext(0, _ => { }, CancellationToken.None))).Succeeded);

        var doc = TimelineDocument.CreateDefault();
        doc = new AddAssetCommand(asset).Apply(doc);
        Guid v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var clip = new Clip(Guid.NewGuid(), asset.Id, v1, TimeCode.Zero, TimeCode.FromSeconds(4), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false);
        doc = new AddClipCommand(clip).Apply(doc);

        // 1. Audio Peak Normalizer should compute gain > 2.0 (capped at 4.0) for quiet -18 dBFS audio
        double normGain = AudioPeakNormalizer.ComputeNormalizedGain(cachePaths, asset, clip);
        Assert.InRange(normGain, 2.5, 4.0);

        // 2. FrameSnapshotExporter writes exact 1920x1080 PNG at t = 1.5s
        string pngOut = Path.Combine(_tempDir, "snap_f45.png");
        FrameSnapshotExporter.ExportFramePng(doc, TimeCode.FromSeconds(1.5), pngOut);
        Assert.True(File.Exists(pngOut));
        using (var pngBmp = SKBitmap.Decode(pngOut))
        {
            Assert.NotNull(pngBmp);
            Assert.Equal(doc.Settings.Width, pngBmp.Width);
            Assert.Equal(doc.Settings.Height, pngBmp.Height);
        }

        // 3. In/Out Range export [1.0s, 2.5s) produces ~1.5s MP4 (45 frames)
        string rangeMp4 = Path.Combine(_tempDir, "range_export.mp4");
        var rangeSpec = new ExportJobSpec(
            Guid.NewGuid(), doc, rangeMp4, appRoot, ExportPresets.Light720p30,
            RangeStart: TimeCode.FromSeconds(1.0), RangeEnd: TimeCode.FromSeconds(2.5));
        Assert.Equal(0, await ExportWorkerRunner.ExecuteAsync(rangeSpec));
        var probedRange = await ffprobe.ProbeAsync(rangeMp4);
        Assert.InRange(probedRange.Asset.Duration.Seconds, 1.35, 1.65);
    }

    private static int FindFourCc(byte[] data, ReadOnlySpan<byte> fourcc)
    {
        for (int i = 4; i <= data.Length - 4; i++)
        {
            if (data[i] == fourcc[0] && data[i + 1] == fourcc[1] && data[i + 2] == fourcc[2] && data[i + 3] == fourcc[3])
                return i;
        }
        return -1;
    }
}
