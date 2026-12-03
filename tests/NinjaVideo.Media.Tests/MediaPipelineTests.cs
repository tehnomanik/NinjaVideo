using NinjaVideo.Core;
using NinjaVideo.Media;
using Xunit;

namespace NinjaVideo.Media.Tests;

public class MediaPipelineTests : IDisposable
{
    private readonly string _tempDir;

    public MediaPipelineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "NinjaVideoMediaPipelineTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ImportPipeline_GeneratesHeadProxyFullProxyAudioWaveThumbs_AndMapsThumbTimesAccurately()
    {
        var binaries = FfmpegLocator.Resolve();
        string sampleMp4 = Path.Combine(_tempDir, "sample_18s.mp4");

        // Create an 18s 720p video with 440Hz sine audio so both head proxy (15s) and full proxy run
        var genRes = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=18",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=18",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "96k",
                "-y", sampleMp4
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(45));
        Assert.Equal(0, genRes.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "appdata"));
        using var service = new MediaImportService(appPaths, binaries: binaries);
        using var session = new ProjectSession(appPaths);

        service.ImportFiles([sampleMp4], session);

        var deadline = DateTime.UtcNow.AddSeconds(60);
        MediaAsset? asset = null;
        string? cacheId = null;

        while (DateTime.UtcNow < deadline)
        {
            asset = session.Document.Assets.FirstOrDefault();
            if (asset is not null)
            {
                if (asset.State == AssetState.Quarantined)
                    break;
                if (!string.IsNullOrEmpty(asset.Fingerprint))
                {
                    cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
                    if (asset.State == AssetState.ReadyWithProxy &&
                        File.Exists(service.CachePaths.GetHeadProxyPath(cacheId)) &&
                        File.Exists(service.CachePaths.GetProxyPath(cacheId)) &&
                        File.Exists(service.CachePaths.GetAudioCachePath(cacheId)) &&
                        File.Exists(service.CachePaths.GetWaveformPath(cacheId)) &&
                        File.Exists(service.CachePaths.GetThumbPath(cacheId, 1)))
                    {
                        break;
                    }
                }
            }
            await Task.Delay(100);
        }

        Assert.NotNull(asset);
        Assert.NotNull(cacheId);
        Assert.True(
            asset!.State == AssetState.ReadyWithProxy,
            $"Expected ReadyWithProxy, got {asset.State}. Error='{asset.ErrorSummary}'. Jobs=[{string.Join(" | ", service.RecentJobRecords.Select(j => $"{j.Kind}:ok={j.Succeeded},hw={j.UsedHardware},enc={j.EncoderName},err={j.ErrorTail}"))}]");
        Assert.True(File.Exists(service.CachePaths.GetHeadProxyPath(cacheId!)));
        Assert.True(File.Exists(service.CachePaths.GetProxyPath(cacheId!)));
        Assert.True(File.Exists(service.CachePaths.GetAudioCachePath(cacheId!)));
        Assert.True(File.Exists(service.CachePaths.GetWaveformPath(cacheId!)));

        // Verify AudioWaveReader (mmapped 48kHz stereo PCM)
        using (var wav = AudioWaveReader.Open(service.CachePaths.GetAudioCachePath(cacheId!)))
        {
            Assert.Equal(48000, wav.SampleRate);
            Assert.Equal(2, wav.Channels);
            Assert.Equal(16, wav.BitsPerSample);
            Assert.True(wav.TotalFrames >= 48000 * 17);

            Span<short> buf = stackalloc short[960];
            int framesRead = wav.ReadFramesInt16(48000, buf);
            Assert.Equal(480, framesRead);
            Assert.Contains(buf.ToArray(), s => s != 0);
        }

        // Verify WaveformReader binary format (NVWV, 8000 Hz, 1000 buckets/sec)
        using (var wave = WaveformReader.Open(service.CachePaths.GetWaveformPath(cacheId!)))
        {
            Assert.Equal(8000u, wave.SampleRate);
            Assert.Equal(1000u, wave.BucketsPerSec);
            Assert.True(wave.BucketCount >= 17000);
            var peak = wave.QueryRange(1.0, 2.0);
            Assert.True(peak.Max > 0 && peak.Min < 0);
        }

        // Verify filmstrip thumbnail index <-> time mapping (2*(n-1) seconds)
        Assert.Equal(0.0, ThumbTimeMapping.GetSourceTimeSeconds(1));
        Assert.Equal(2.0, ThumbTimeMapping.GetSourceTimeSeconds(2));
        Assert.Equal(4.0, ThumbTimeMapping.GetSourceTimeSeconds(3));
        Assert.True(File.Exists(service.CachePaths.GetThumbPath(cacheId!, 5))); // t=8.0s
    }

    [Fact]
    public async Task VerticalRotatedVideo_BakesPortraitOrientationIntoProxy()
    {
        var binaries = FfmpegLocator.Resolve();
        string rawSrc = Path.Combine(_tempDir, "landscape_raw.mp4");
        string verticalSrc = Path.Combine(_tempDir, "portrait_rotated.mp4");

        // Coded 640x360, then attach 90-degree displaymatrix rotation via remux -> display 360x640
        var genRes1 = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=2",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-y", rawSrc
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(20));
        Assert.Equal(0, genRes1.ExitCode);

        var genRes2 = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-display_rotation:v:0", "90",
                "-i", rawSrc,
                "-c", "copy",
                "-y", verticalSrc
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(20));
        Assert.Equal(0, genRes2.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "rot_appdata"));
        using var service = new MediaImportService(appPaths, binaries: binaries);
        using var session = new ProjectSession(appPaths);
        service.ImportFiles([verticalSrc], session);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        MediaAsset? asset = null;
        while (DateTime.UtcNow < deadline)
        {
            asset = session.Document.Assets.FirstOrDefault();
            if (asset?.State is AssetState.ReadyWithProxy or AssetState.Quarantined) break;
            await Task.Delay(75);
        }

        Assert.NotNull(asset);
        Assert.True(
            asset!.State == AssetState.ReadyWithProxy,
            $"Expected ReadyWithProxy, got {asset.State}. Error='{asset.ErrorSummary}'. Jobs=[{string.Join(" | ", service.RecentJobRecords.Select(j => $"{j.Kind}:ok={j.Succeeded},hw={j.UsedHardware},enc={j.EncoderName},err={j.ErrorTail}"))}]");
        Assert.True(asset.Width < asset.Height, $"Expected portrait display dims, got {asset.Width}x{asset.Height}");

        string proxyPath = service.CachePaths.GetProxyPath(AssetFingerprint.GetCacheId(asset.Fingerprint));
        var proxyProbe = await service.Ffprobe!.ProbeAsync(proxyPath);
        Assert.True(proxyProbe.Asset.Width < proxyProbe.Asset.Height,
            $"Expected rotation baked into portrait proxy, got {proxyProbe.Asset.Width}x{proxyProbe.Asset.Height}");
    }

    [Fact]
    public void SharedFingerprintCache_ManifestGc_AndWindowsLockTolerance()
    {
        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "gc_appdata"));
        appPaths.EnsureDirectoriesExist();
        var cachePaths = new MediaCachePaths(appPaths);
        var cacheManager = new CacheManager(cachePaths);

        string mediaFile = Path.Combine(_tempDir, "shared.mp4");
        File.WriteAllText(mediaFile, "shared media bytes");
        string fp = AssetFingerprint.ComputeFingerprint(mediaFile);
        string cacheId = AssetFingerprint.GetCacheId(fp);

        // Simulate global cache populated once
        string cacheDir = cachePaths.GetAssetCacheDir(cacheId);
        Directory.CreateDirectory(cacheDir);
        File.WriteAllBytes(cachePaths.GetProxyPath(cacheId), new byte[2048]);

        var asset = new MediaAsset(Guid.NewGuid(), MediaKind.Video, mediaFile, fp,
            TimeCode.FromSeconds(5), Rational.Fps30, 1920, 1080, 0, "bt709");

        string proj1 = Path.Combine(_tempDir, "p1.nvp");
        string proj2 = Path.Combine(_tempDir, "p2.nvp");
        var doc = TimelineDocument.CreateDefault() with { Assets = [asset] };

        ProjectSerializer.SaveProject(proj1, doc, appPaths, "proj1");
        ProjectSerializer.SaveProject(proj2, doc, appPaths, "proj2");

        // Deleting project 1 + its manifest leaves cache intact (referenced by proj2)
        File.Delete(proj1);
        File.Delete(appPaths.GetManifestPath("proj1"));
        var gc1 = cacheManager.CollectGarbage(Array.Empty<string>(), ignoreGracePeriod: true);
        Assert.Equal(0, gc1.DeletedFolders);
        Assert.True(Directory.Exists(cacheDir));

        // Remove proj2 manifest, but hold a Windows file lock on proxy.mkv -> GC skips cleanly!
        File.Delete(appPaths.GetManifestPath("proj2"));
        using (var lockStream = new FileStream(cachePaths.GetProxyPath(cacheId), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var gcLocked = cacheManager.CollectGarbage(Array.Empty<string>(), ignoreGracePeriod: true);
            Assert.Equal(0, gcLocked.DeletedFolders);
            Assert.Equal(1, gcLocked.SkippedLockedFolders);
            Assert.True(Directory.Exists(cacheDir));
        }

        // Once lock is released, GC reclaims the unreferenced cache
        var gcClean = cacheManager.CollectGarbage(Array.Empty<string>(), ignoreGracePeriod: true);
        Assert.Equal(1, gcClean.DeletedFolders);
        Assert.False(Directory.Exists(cacheDir));
    }

    [Fact]
    public async Task RelinkAsset_DetectsMissingFile_AndReusesIdenticalFingerprintCache()
    {
        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "relink_appdata"));
        using var service = new MediaImportService(appPaths);
        using var session = new ProjectSession(appPaths);

        string original = Path.Combine(_tempDir, "orig.png");
        File.WriteAllBytes(original, [1, 2, 3, 4, 5]);
        string fp = AssetFingerprint.ComputeFingerprint(original);

        var asset = new MediaAsset(Guid.NewGuid(), MediaKind.Image, original, fp,
            TimeCode.Zero, Rational.Fps30, 100, 100, 0, "bt709");
        session.Commands.Execute(new AddAssetCommand(asset));

        string moved = Path.Combine(_tempDir, "moved.png");
        File.Move(original, moved);

        var missing = CacheManager.VerifyProjectAssets(session.Document);
        Assert.Single(missing);

        var validation = await CacheManager.ValidateRelinkTargetAsync(asset, moved);
        Assert.True(validation.IsValid);
        Assert.True(validation.ExactFingerprintMatch);

        session.Commands.Execute(new RelinkAssetCommand(asset.Id, moved, validation.Fingerprint));
        Assert.Empty(CacheManager.VerifyProjectAssets(session.Document));

        // Undoable relink
        session.Commands.Undo();
        Assert.Single(CacheManager.VerifyProjectAssets(session.Document));
    }

    [Fact]
    public async Task HardwareProxyFailure_FallsBackToSoftwareArgsWithinRetryBudget()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "hw_fallback.mp4");
        var genRes = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=2",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-y", src
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(20));
        Assert.Equal(0, genRes.ExitCode);

        var asset = (await new FfprobeService(binaries.FfprobePath).ProbeAsync(src)).Asset;
        var cachePaths = new MediaCachePaths(new AppDataPaths(Path.Combine(_tempDir, "fb_appdata")));
        var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);

        // Verify BuildProxyArgs selects software args on fallback (hw: null) vs hardware args when probed
        var swArgs = MediaJobs.BuildProxyArgs(asset, Rational.Fps30, null, headOnly: false, "out.mkv");
        Assert.Contains("libx264", swArgs);
        Assert.Contains("fastdecode", swArgs);

        // Simulate attempt 0 hardware failure -> attempt 1 software fallback inside JobFarm retry budget
        using var farm = new JobFarm();
        var tcs = new TaskCompletionSource<JobRecord>();
        farm.Enqueue(new MediaJob
        {
            AssetId = asset.Id,
            Kind = "proxy-full",
            Lane = JobLane.Transcode,
            Priority = JobPriority.Import,
            RunAsync = ctx => ctx.Attempt == 0
                ? Task.FromResult(new JobOutcome(false, UsedHardware: true, EncoderName: "simulated_hw_fail", ErrorTail: "simulated hw failure"))
                : MediaJobs.RunProxyTranscodeAsync(binaries.FfmpegPath, asset, Rational.Fps30, cachePaths, hwProbe, headOnly: false, ctx),
            OnCompleted = rec => tcs.TrySetResult(rec)
        });

        var record = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(record.Succeeded);
        Assert.False(record.UsedHardware);
        Assert.Equal("libx264", record.EncoderName);
        Assert.True(File.Exists(cachePaths.GetProxyPath(AssetFingerprint.GetCacheId(asset.Fingerprint))));
    }

    [Fact]
    public async Task Import_UndoRedo_PreservesProbedMetadataAndNeverRevertsToPlaceholder()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "undoredo_probe.mp4");
        var genRes = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=2",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-y", src
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(20));
        Assert.Equal(0, genRes.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "undoredo_probe_appdata"));
        using var service = new MediaImportService(appPaths, binaries: binaries);
        using var session = new ProjectSession(appPaths);
        service.ImportFiles([src], session);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && session.Document.Assets.Length == 0)
            await Task.Delay(40);

        Assert.Single(session.Document.Assets);
        var probed = session.Document.Assets[0];
        Assert.True(probed.Duration > TimeCode.Zero);
        Assert.Equal(640, probed.Width);
        Assert.Equal(360, probed.Height);

        session.Commands.Undo();
        Assert.Empty(session.Document.Assets);

        session.Commands.Redo();
        Assert.Single(session.Document.Assets);
        var redone = session.Document.Assets[0];
        Assert.Equal(probed.Duration, redone.Duration);
        Assert.Equal(640, redone.Width);
        Assert.Equal(360, redone.Height);
        Assert.NotEqual(AssetState.Probing, redone.State);
    }

    [Fact]
    public async Task Import_CrashBeforeSave_ReopenRecoversFullProbedAsset()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "crash_probe.mp4");
        var genRes = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30:d=2",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-y", src
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(20));
        Assert.Equal(0, genRes.ExitCode);

        string projectPath = Path.Combine(_tempDir, "probe_journal.nvp");
        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "crash_probe_appdata"));
        MediaAsset expected;

        using (var service = new MediaImportService(appPaths, binaries: binaries))
        using (var session = new ProjectSession(appPaths))
        {
            session.SaveProject(projectPath);
            service.ImportFiles([src], session);

            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline && session.Document.Assets.Length == 0)
                await Task.Delay(40);

            Assert.Single(session.Document.Assets);
            expected = session.Document.Assets[0];
        }

        using var reopened = new ProjectSession(appPaths);
        var result = reopened.OpenProject(projectPath);

        Assert.Null(result.Warning);
        Assert.Single(reopened.Document.Assets);
        var recovered = reopened.Document.Assets[0];
        Assert.Equal(expected.Duration, recovered.Duration);
        Assert.Equal(640, recovered.Width);
        Assert.Equal(360, recovered.Height);
    }

    [Fact]
    public void VaapiProbeTestArgs_IncludeVaapiDeviceFlag()
    {
        var args = HardwareEncoderProbe.BuildProbeTestArgsForEncoder("h264_vaapi", "/tmp/probe.mkv");
        int devIdx = args.ToList().IndexOf("-vaapi_device");
        int inputIdx = args.ToList().IndexOf("-i");

        Assert.True(devIdx >= 0, "Expected -vaapi_device in h264_vaapi probe args.");
        Assert.True(devIdx < inputIdx, "-vaapi_device must precede -i testsrc2.");
        Assert.Equal("/dev/dri/renderD128", args[devIdx + 1]);
    }

    [Fact]
    public void BuildProxyArgs_WhitelistsValidColorTagsAndDropsUnrecognizedOrOnRetry()
    {
        var asset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Video, "in.mp4", "1-2",
            TimeCode.FromSeconds(5), Rational.Fps30, 1920, 1080, 0,
            ColorMatrix: "bt601",
            ColorPrimaries: "bogus_primaries",
            ColorTransfer: "bt601");

        var argsAttempt0 = MediaJobs.BuildProxyArgs(asset, Rational.Fps30, null, headOnly: false, "out.mkv", includeColorTags: true);
        Assert.Contains("-colorspace", argsAttempt0);
        Assert.Contains("smpte170m", argsAttempt0);
        Assert.DoesNotContain("-color_primaries", argsAttempt0);
        Assert.DoesNotContain("-color_trc", argsAttempt0);

        var argsRetry = MediaJobs.BuildProxyArgs(asset, Rational.Fps30, null, headOnly: false, "out.mkv", includeColorTags: false);
        Assert.DoesNotContain("-colorspace", argsRetry);
        Assert.DoesNotContain("-color_primaries", argsRetry);
        Assert.DoesNotContain("-color_trc", argsRetry);
    }

    [Fact]
    public void WaveformReader_QueryRange_AggregatesBeyond65536Buckets()
    {
        string path = Path.Combine(_tempDir, "long.wave.bin");
        // 80,000 buckets = 80 seconds @ 1000 buckets/s; place strong peak at bucket 75,000 (75s)
        var peaks = new WaveformPeak[80_000];
        for (int i = 0; i < peaks.Length; i++)
            peaks[i] = new WaveformPeak(-10, 10);
        peaks[75_000] = new WaveformPeak(-25000, 28000);

        WaveformReader.WriteFile(path, peaks);
        using var reader = WaveformReader.Open(path);

        var whole = reader.QueryRange(0.0, 80.0);
        Assert.Equal(-25000, whole.Min);
        Assert.Equal(28000, whole.Max);
    }

    [Fact]
    public async Task ThumbnailsJob_RequiresCompletionMarker_RebuildsPartialFilmstrip()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "thumb_marker.mp4");
        var genRes = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=320x180:r=30:d=5",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-y", src
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(20));
        Assert.Equal(0, genRes.ExitCode);

        var asset = (await new FfprobeService(binaries.FfprobePath).ProbeAsync(src)).Asset;
        var cachePaths = new MediaCachePaths(new AppDataPaths(Path.Combine(_tempDir, "thumb_appdata")));
        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);

        // Simulate partial crash: only 000001.jpg exists with NO .complete marker
        string thumbsDir = cachePaths.GetThumbsDir(cacheId);
        Directory.CreateDirectory(thumbsDir);
        File.WriteAllBytes(cachePaths.GetThumbPath(cacheId, 1), [1, 2, 3]);

        var outcome = await MediaJobs.RunThumbnailsAsync(
            binaries.FfmpegPath,
            asset,
            cachePaths,
            new JobExecutionContext(0, _ => { }, CancellationToken.None));

        Assert.True(outcome.Succeeded);
        Assert.True(File.Exists(Path.Combine(thumbsDir, ".complete")));
        Assert.True(File.Exists(cachePaths.GetThumbPath(cacheId, 2)));
    }

    [Fact]
    public async Task GlobalFramePool_ConcurrentDecoderAndEviction_NeverDeadlocks()
    {
        // Tight 16 MB pool budget with 48-frame decoders (960x540 BGRA = ~2.07 MB/frame) forces heavy eviction every rent.
        using var pool = new GlobalFramePool(16L * 1024 * 1024);
        using var decA = new ClipDecoder(Guid.NewGuid(), pool, () => null, () => 0);
        using var decB = new ClipDecoder(Guid.NewGuid(), pool, () => null, () => 0);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var exceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        // Thread 1: decoder cache lock -> pool TouchCachedFrame / InsertIntoCache
        var t1 = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 600 && !cts.IsCancellationRequested; i++)
                {
                    var buf = pool.Rent(960, 540, i * 0.033, 0.033, 1);
                    decA.InsertIntoCache(buf);
                    var got = decA.TryGetFrame(i * 0.033, allowStale: true, out _);
                    got?.Release();
                }
            }
            catch (Exception ex) { exceptions.Add(ex); }
        });

        // Thread 2: pool Rent/Evict -> decoder EvictSpecificBuffer + concurrent TryGetFrame
        var t2 = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 600 && !cts.IsCancellationRequested; i++)
                {
                    var buf = pool.Rent(960, 540, i * 0.033, 0.033, 1);
                    decB.InsertIntoCache(buf);
                    var gotA = decA.TryGetFrame(i * 0.033, allowStale: true, out _);
                    gotA?.Release();
                    var gotB = decB.TryGetFrame(i * 0.033, allowStale: true, out _);
                    gotB?.Release();
                }
            }
            catch (Exception ex) { exceptions.Add(ex); }
        });

        await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(exceptions);
        Assert.True(pool.LiveBytes <= pool.BudgetBytes, $"Pool live bytes ({pool.LiveBytes}) exceeded budget ({pool.BudgetBytes}).");
    }

    [Fact]
    public void CacheManager_EnumerateAndDeleteAssetCache_TracksProjectAndUnusedEntries()
    {
        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "cache_enum_appdata"));
        var cachePaths = new MediaCachePaths(appPaths);
        var cacheMgr = new CacheManager(cachePaths);

        string fpInProj = "abc-100-1";
        string fpUnused = "def-200-2";
        string cidInProj = AssetFingerprint.GetCacheId(fpInProj);
        string cidUnused = AssetFingerprint.GetCacheId(fpUnused);

        Directory.CreateDirectory(cachePaths.GetAssetCacheDir(cidInProj));
        Directory.CreateDirectory(cachePaths.GetThumbsDir(cidInProj));
        File.WriteAllBytes(cachePaths.GetProxyPath(cidInProj), new byte[1200]);
        File.WriteAllBytes(cachePaths.GetAudioCachePath(cidInProj), new byte[400]);
        File.WriteAllBytes(cachePaths.GetThumbPath(cidInProj, 1), new byte[150]);
        cacheMgr.TouchCacheAccess(cidInProj, @"C:\Videos\clip_in_project.mp4");

        Directory.CreateDirectory(cachePaths.GetAssetCacheDir(cidUnused));
        File.WriteAllBytes(cachePaths.GetHeadProxyPath(cidUnused), new byte[700]);
        File.WriteAllBytes(cachePaths.GetWaveformPath(cidUnused), new byte[300]);
        cacheMgr.TouchCacheAccess(cidUnused, @"C:\Old\unused_clip.mov");

        var assetId = Guid.NewGuid();
        var doc = TimelineDocument.CreateEmpty() with
        {
            Assets =
            [
                new MediaAsset(
                    assetId, MediaKind.Video, @"C:\Videos\clip_in_project.mp4", fpInProj,
                    TimeCode.FromSeconds(10), Rational.Fps30, 1920, 1080, 0, "bt709",
                    AssetState.ReadyWithProxy, 100, null, true)
            ]
        };

        var entries = cacheMgr.EnumerateCachedAssets(doc);
        Assert.Equal(2, entries.Count);

        var inProj = Assert.Single(entries, e => e.CacheId == cidInProj);
        Assert.True(inProj.IsInCurrentProject);
        Assert.Equal(assetId, inProj.ProjectAssetId);
        Assert.Equal("clip_in_project.mp4", inProj.DisplayName);
        Assert.True(inProj.HasProxy);
        Assert.True(inProj.HasAudioCache);
        Assert.Equal(1, inProj.ThumbCount);
        Assert.True(inProj.TotalBytes >= 1750);
        Assert.Equal(inProj.TotalBytes, cacheMgr.GetAssetCacheBytes(cidInProj));

        var unused = Assert.Single(entries, e => e.CacheId == cidUnused);
        Assert.False(unused.IsInCurrentProject);
        Assert.Null(unused.ProjectAssetId);
        Assert.Equal("unused_clip.mov", unused.DisplayName);
        Assert.Equal(@"C:\Old\unused_clip.mov", unused.OriginalPath);
        Assert.True(unused.HasHeadProxy);
        Assert.True(unused.HasWaveform);
        Assert.False(unused.HasProxy);

        bool deleted = cacheMgr.DeleteAssetCache(cidInProj, out long reclaimed);
        Assert.True(deleted);
        Assert.True(reclaimed >= 1750);
        Assert.Equal(0L, cacheMgr.GetAssetCacheBytes(cidInProj));

        var after = cacheMgr.EnumerateCachedAssets(doc);
        Assert.Single(after);
        Assert.Equal(cidUnused, after[0].CacheId);
    }

    [Fact]
    public async Task DirectMode_SkipsProxyAndAudioOnImport_AndExplicitTranscodeSwitchesToProxy()
    {
        var binaries = FfmpegLocator.Resolve();
        string src = Path.Combine(_tempDir, "direct_test_2s.mp4");
        var genRes = await SubprocessRunner.RunAsync(
            binaries.FfmpegPath,
            [
                "-nostdin", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=1920x1080:r=30:d=2",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "128k",
                "-y", src
            ],
            CancellationToken.None,
            TimeSpan.FromSeconds(25));
        Assert.Equal(0, genRes.ExitCode);

        var appPaths = new AppDataPaths(Path.Combine(_tempDir, "direct_mode_appdata"));
        using var service = new MediaImportService(appPaths, binaries: binaries)
        {
            DirectMode = true,
            AutoExtractAudio = false
        };
        using var session = new ProjectSession(appPaths);

        int genBumpCount = 0;
        service.DecoderGenerationBumped += (_, _) => Interlocked.Increment(ref genBumpCount);

        service.ImportFiles([src], session);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var cur = session.Document.Assets.FirstOrDefault();
            if (cur is not null && !string.IsNullOrEmpty(cur.Fingerprint))
            {
                string c = AssetFingerprint.GetCacheId(cur.Fingerprint);
                if (File.Exists(service.CachePaths.GetThumbPath(c, 1)))
                    break;
            }
            await Task.Delay(50);
        }
        await Task.Delay(200);

        Assert.Single(session.Document.Assets);
        var asset = session.Document.Assets[0];
        Assert.Equal(AssetState.Ready, asset.State);

        string cid = AssetFingerprint.GetCacheId(asset.Fingerprint);
        Assert.False(File.Exists(service.CachePaths.GetProxyPath(cid)));
        Assert.False(File.Exists(service.CachePaths.GetHeadProxyPath(cid)));
        Assert.False(File.Exists(service.CachePaths.GetAudioCachePath(cid)));
        Assert.False(File.Exists(service.CachePaths.GetWaveformPath(cid)));
        Assert.True(File.Exists(service.CachePaths.GetThumbPath(cid, 1)));

        // Direct ClipDecoder downscales 1920x1080 to preview <= 960x540 cleanly
        using var pool = new GlobalFramePool();
        using (var directDec = new ClipDecoder(asset.Id, pool, () => (asset.OriginalPath, true), () => service.GetDecoderGeneration(asset.Id)))
        {
            PinnedFrameBuffer? frame = null;
            var decDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < decDeadline)
            {
                frame = directDec.TryGetFrame(0.2, allowStale: true, out bool isStale);
                if (frame is not null && !isStale) break;
                frame?.Release();
                frame = null;
                directDec.Request(0.2, 1, isPrefetch: false);
                await Task.Delay(30);
            }
            Assert.NotNull(frame);
            Assert.Equal(960, frame!.Width);
            Assert.Equal(540, frame.Height);
            frame.Release();
        }

        // Now explicitly trigger Audio Extract + Video Proxy Transcode on the same asset
        Assert.True(service.QueueAudioExtractForAsset(asset, session));
        Assert.True(service.QueueVideoProxyForAsset(asset, session));

        var trDeadline = DateTime.UtcNow.AddSeconds(40);
        while (DateTime.UtcNow < trDeadline)
        {
            var cur = session.Document.Assets[0];
            if (cur.State == AssetState.ReadyWithProxy &&
                File.Exists(service.CachePaths.GetProxyPath(cid)) &&
                File.Exists(service.CachePaths.GetAudioCachePath(cid)) &&
                File.Exists(service.CachePaths.GetWaveformPath(cid)))
            {
                break;
            }
            await Task.Delay(50);
        }

        Assert.Equal(AssetState.ReadyWithProxy, session.Document.Assets[0].State);
        Assert.True(genBumpCount >= 1);
        Assert.True(File.Exists(service.CachePaths.GetProxyPath(cid)));
        Assert.True(File.Exists(service.CachePaths.GetAudioCachePath(cid)));
        Assert.True(File.Exists(service.CachePaths.GetWaveformPath(cid)));
    }
}
