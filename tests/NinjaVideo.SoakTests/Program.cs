using System.Buffers.Binary;
using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using NinjaVideo.App.Controls;
using NinjaVideo.Audio;
using NinjaVideo.Compositing;
using NinjaVideo.Core;
using NinjaVideo.Media;

namespace NinjaVideo.SoakTests;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--bench-m3")
        {
            return RunM3TimelineBenchmark();
        }

        if (args.Length >= 1 && args[0] == "--bench-export-4k")
        {
            return Run4kExportGateBenchmark().GetAwaiter().GetResult();
        }

        if (args.Length >= 1 && args[0] == "--soak-export-10min")
        {
            return Run10MinExportPipeSoak().GetAwaiter().GetResult();
        }

        if (args.Length >= 2 && args[0] == "--save-loop")
        {
            return RunSaveLoop(args[1]);
        }

        if (args.Length >= 1 && args[0].StartsWith("--soak-seconds=", StringComparison.OrdinalIgnoreCase))
        {
            int seconds = int.Parse(args[0]["--soak-seconds=".Length..]);
            return RunPlaybackSoak(seconds);
        }

        Console.WriteLine($"NinjaVideo SoakTests harness — use --soak-seconds=N or --save-loop <path>");
        return 0;
    }

    private static int RunPlaybackSoak(int durationSeconds)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "NinjaVideoSoak", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var paths = new AppDataPaths(tempRoot);
            paths.EnsureDirectoriesExist();
            var cachePaths = new MediaCachePaths(paths);

            string dummyAudio = Path.Combine(tempRoot, "tone.wav");
            File.WriteAllBytes(dummyAudio, [1, 2, 3]);
            string fp = AssetFingerprint.ComputeFingerprint(dummyAudio);
            WriteSineWav(cachePaths.GetAudioCachePath(AssetFingerprint.GetCacheId(fp)), 48000, 2, 20.0, 440.0);

            var asset = new MediaAsset(
                Guid.NewGuid(), MediaKind.Audio, dummyAudio, fp,
                TimeCode.FromSeconds(20), Rational.Fps30, 0, 0, 0, "bt709", HasAudio: true);

            var doc = TimelineDocument.CreateDefault();
            doc = new AddAssetCommand(asset).Apply(doc);
            Guid a1 = doc.Tracks.First(t => t.Kind == TrackKind.Audio).Id;
            doc = new AddClipCommand(new Clip(
                Guid.NewGuid(), asset.Id, a1, TimeCode.Zero, TimeCode.FromSeconds(20),
                TimeCode.Zero, 0.8, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);

            var snap = new TimelineSnapshot(1, doc);
            using var output = new MiniaudioOutput(useNullDevice: true);
            var clock = new MasterClock(output);
            using var readers = new AudioReaderCache(cachePaths);
            var mixer = new AudioMixer(readers);
            using var feeder = new AudioFeeder(output, mixer, () => snap);
            using var pool = new GlobalFramePool();
            using var resolver = new PreviewFrameResolver(pool, cachePaths);
            var compositor = new Compositor();
            using var controller = new PlaybackController(output, clock, feeder, resolver, compositor, () => snap);

            controller.Play();
            Thread.Sleep(50);

            long initialGen2 = GC.CollectionCount(2);
            long initialMem = GC.GetTotalMemory(true);
            float[] period = new float[480 * 2];
            var sw = Stopwatch.StartNew();

            while (sw.Elapsed.TotalSeconds < durationSeconds)
            {
                output.PumpFrames(480, period);
                if (clock.NowSeconds >= 18.0)
                    controller.Seek(TimeCode.Zero);
                Thread.Sleep(10);
            }

            long finalGen2 = GC.CollectionCount(2);
            long finalMem = GC.GetTotalMemory(true);

            Console.WriteLine($"Soak {durationSeconds}s: AudioDrops={output.AudioDropouts}, VideoDrops={controller.DroppedVideoFrames}, DriftMs={controller.LastAvDriftMs:F2}, Gen2Delta={finalGen2 - initialGen2}, MemDeltaKB={(finalMem - initialMem) / 1024}");
            return output.AudioDropouts == 0 ? 0 : 1;
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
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
                short s = (short)(Math.Sin(2.0 * Math.PI * frequencyHz * (frame + i) / sampleRate) * 16000);
                for (int c = 0; c < channels; c++)
                    BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan((i * channels + c) * 2, 2), s);
            }
            fs.Write(buf, 0, batch * channels * 2);
            frame += batch;
        }
    }

    private static int RunSaveLoop(string projectPath)
    {
        string rootDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectPath))!, "appdata");
        var paths = new AppDataPaths(rootDir);
        using var session = new ProjectSession(paths, autosaveInterval: TimeSpan.FromMilliseconds(20));

        var asset = new MediaAsset(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            MediaKind.Video,
            "/media/sample.mp4",
            "1024-123456",
            TimeCode.FromSeconds(120),
            Rational.Fps30,
            1920,
            1080,
            0,
            "bt709");

        session.Commands.Execute(new AddAssetCommand(asset));
        session.SaveProject(projectPath);

        Guid v1 = session.Document.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var fps = session.Document.Settings.Fps;

        long tick = 0;
        while (true)
        {
            var clipId = Guid.NewGuid();
            var start = TimeCode.FromFrames((tick % 20) * 30, fps);
            session.Commands.Execute(new AddClipCommand(new Clip(
                clipId,
                asset.Id,
                v1,
                TimeCode.Zero,
                TimeCode.FromFrames(30, fps),
                start,
                1.0,
                TimeCode.Zero,
                TimeCode.Zero,
                false)));

            session.Autosave.TryAutosaveNow(out _);

            if (tick % 3 == 0)
            {
                session.SaveProject(projectPath);
            }

            if (session.Document.Clips.Length > 15)
            {
                var first = session.Document.Clips[0];
                session.Commands.Execute(new DeleteClipCommand(first.Id, Ripple: false));
            }

            tick++;
        }
    }

    private static int RunM3TimelineBenchmark()
    {
        AppBuilder.Configure<Application>()
            .UsePlatformDetect()
            .UseSkia()
            .SetupWithoutStarting();

        var doc = TimelineDocument.CreateDefault();
        var fps = doc.Settings.Fps;
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var a1 = doc.Tracks.First(t => t.Kind == TrackKind.Audio).Id;

        var vAsset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Video, "/media/clip.mp4", "100-1",
            TimeCode.FromSeconds(120), Rational.Fps30, 1920, 1080, 0, "bt709", HasAudio: true);
        var aAsset = new MediaAsset(
            Guid.NewGuid(), MediaKind.Audio, "/media/sfx.wav", "200-1",
            TimeCode.FromSeconds(120), Rational.Fps30, 0, 0, 0, "bt709", HasAudio: true);

        doc = new AddAssetCommand(vAsset).Apply(doc);
        doc = new AddAssetCommand(aAsset).Apply(doc);

        var stack = new CommandStack(doc);
        Guid lastClipId = Guid.Empty;
        for (int i = 0; i < 100; i++)
        {
            var vid = Guid.NewGuid();
            lastClipId = vid;
            stack.Execute(new AddClipCommand(new Clip(
                vid, vAsset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(60, fps),
                TimeCode.FromFrames(i * 60L, fps), 1.0, TimeCode.FromFrames(5, fps), TimeCode.FromFrames(5, fps), false)));

            var aid = Guid.NewGuid();
            stack.Execute(new AddClipCommand(new Clip(
                aid, aAsset.Id, a1, TimeCode.Zero, TimeCode.FromFrames(60, fps),
                TimeCode.FromFrames(i * 60L, fps), 0.9, TimeCode.FromFrames(4, fps), TimeCode.Zero, false)));
        }

        var timeline = new TimelineControl
        {
            Document = stack.Document,
            Width = 1400,
            Height = 260,
            SelectedClipId = lastClipId
        };
        timeline.Measure(new Size(1400, 260));
        timeline.Arrange(new Rect(0, 0, 1400, 260));

        using var rtb = new RenderTargetBitmap(new PixelSize(1400, 260), new Vector(96, 96));

        // Warmup JIT & caches
        for (int i = 0; i < 5; i++)
            rtb.Render(timeline);

        // Measure 120 frames across zoom (all 200 clips in view + zoomed pan) and live drag updates
        stack.BeginTransaction("Drag benchmark");
        double totalMs = 0.0;
        double maxMs = 0.0;
        int maxFrame = 0;
        for (int f = 0; f < 120; f++)
        {
            timeline.PixelsPerFrame = f < 40 ? 0.22 : (f < 80 ? 2.5 : 0.8);
            timeline.ScrollOffsetSeconds = (f % 40) * 1.5;
            stack.PreviewInTransaction(new MoveClipCommand(lastClipId, v1, TimeCode.FromFrames(6000 + f, fps)));
            timeline.Document = stack.Document;
            timeline.Playhead = TimeCode.FromFrames(f * 30L, fps);

            var sw = Stopwatch.StartNew();
            rtb.Render(timeline);
            sw.Stop();

            double ms = sw.Elapsed.TotalMilliseconds;
            totalMs += ms;
            if (ms > maxMs) { maxMs = ms; maxFrame = f; }
        }
        stack.CancelTransaction();

        double avgMs = totalMs / 120.0;
        Console.WriteLine($"M3 Bench 200-clip TimelineControl (1400x260 Skia Render): AvgMs={avgMs:F2}, MaxMs={maxMs:F2} (frame={maxFrame}), EstFps={1000.0 / avgMs:F1}");

        // Verify TimelineMediaCache enforces bounded LRU eviction + clean disposal
        using var mediaCache = new TimelineMediaCache(
            new MediaCachePaths(new AppDataPaths(Path.Combine(Path.GetTempPath(), "nv-cache-lru-check"))),
            maxThumbnails: 16,
            disposeDispatcher: a => a());

        for (int i = 0; i < 40; i++)
        {
            var bmp = new WriteableBitmap(new PixelSize(16, 9), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
            mediaCache.InsertThumbnailForTest($"thumb:{i}", bmp);
        }

        if (mediaCache.CachedThumbnailCount != 16)
        {
            Console.WriteLine($"ERROR: Expected bounded LRU count 16, got {mediaCache.CachedThumbnailCount}");
            return 2;
        }
        Console.WriteLine($"M3 Cache LRU verified: CachedThumbnailCount={mediaCache.CachedThumbnailCount}/{mediaCache.MaxThumbnails}");

        return avgMs <= 8.0 ? 0 : 1;
    }

    private static async Task<int> Run4kExportGateBenchmark()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "NinjaVideo4kGate", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var binaries = FfmpegLocator.Resolve();
            string src4kA = Path.Combine(tempRoot, "4k_a.mp4");
            string src4kB = Path.Combine(tempRoot, "4k_b.mp4");

            await SubprocessRunner.RunAsync(binaries.FfmpegPath,
                ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=3840x2160:r=30:d=3", "-f", "lavfi", "-i", "sine=f=440:r=48000:d=3", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-y", src4kA],
                CancellationToken.None, TimeSpan.FromSeconds(45));
            await SubprocessRunner.RunAsync(binaries.FfmpegPath,
                ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x1E64A8:s=3840x2160:r=30:d=3", "-f", "lavfi", "-i", "sine=f=550:r=48000:d=3", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-y", src4kB],
                CancellationToken.None, TimeSpan.FromSeconds(45));

            var ffprobe = new FfprobeService(binaries.FfprobePath);
            var assetA = (await ffprobe.ProbeAsync(src4kA)).Asset;
            var assetB = (await ffprobe.ProbeAsync(src4kB)).Asset;

            var doc = TimelineDocument.CreateDefault() with { Settings = new ProjectSettings(Rational.Fps30, 3840, 2160, 48000) };
            doc = new AddAssetCommand(assetA).Apply(doc);
            doc = new AddAssetCommand(assetB).Apply(doc);
            Guid v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
            var idA = Guid.NewGuid();
            var idB = Guid.NewGuid();
            doc = new AddClipCommand(new Clip(idA, assetA.Id, v1, TimeCode.Zero, TimeCode.FromSeconds(2), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
            doc = new AddClipCommand(new Clip(idB, assetB.Id, v1, TimeCode.FromSeconds(1), TimeCode.FromSeconds(2), TimeCode.FromSeconds(2), 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);
            doc = new AddTransitionCommand(new Transition(Guid.NewGuid(), v1, idA, idB, TransitionType.CrossFade, TimeCode.FromSeconds(1))).Apply(doc);

            string appRoot = Path.Combine(tempRoot, "appdata");
            var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);
            var probe = await hwProbe.ProbeAsync();
            var presets = ExportPresets.GetAvailablePresets(probe.Hardware)
                .Where(p => p.Width == 3840)
                .ToList();

            foreach (var preset in presets)
            {
                string outMp4 = Path.Combine(tempRoot, $"out-{preset.Id}.mp4");
                var sw = Stopwatch.StartNew();
                int rc = await ExportWorkerRunner.ExecuteAsync(new ExportJobSpec(Guid.NewGuid(), doc, outMp4, appRoot, preset));
                sw.Stop();
                if (rc != 0 || !File.Exists(outMp4))
                {
                    Console.WriteLine($"4K Gate FAILED for {preset.DisplayName}");
                    return 1;
                }
                double sec = sw.Elapsed.TotalSeconds;
                double fps = 120.0 / sec; // 4 s * 30 fps = 120 frames
                double rt = 4.0 / sec;
                long sizeKb = new FileInfo(outMp4).Length / 1024;
                Console.WriteLine($"4K Gate [{preset.DisplayName} | {preset.EncoderSummary}]: Frames=120, WallSec={sec:F2}s, EffFps={fps:F2}, Realtime={rt:F2}x, SizeKB={sizeKb}");
            }
            return 0;
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task<int> Run10MinExportPipeSoak()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "NinjaVideo10MinExport", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var binaries = FfmpegLocator.Resolve();
            // Still-image timeline (10 minutes @ 30fps = 18,000 frames) + 10-min audio wav to stress 18,000 rawvideo frames & continuous -progress pipe:1 drain without deadlocking
            string imgPath = Path.Combine(tempRoot, "bg.png");
            await SubprocessRunner.RunAsync(binaries.FfmpegPath,
                ["-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x2B4C7E:s=1280x720", "-frames:v", "1", "-y", imgPath],
                CancellationToken.None, TimeSpan.FromSeconds(15));

            var ffprobe = new FfprobeService(binaries.FfprobePath);
            var imgAsset = (await ffprobe.ProbeAsync(imgPath)).Asset;

            var doc = TimelineDocument.CreateDefault();
            doc = new AddAssetCommand(imgAsset).Apply(doc);
            Guid v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
            doc = new AddClipCommand(new Clip(Guid.NewGuid(), imgAsset.Id, v1, TimeCode.Zero, TimeCode.FromSeconds(600), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc);

            var hwProbe = new HardwareEncoderProbe(binaries.FfmpegPath);
            var probe = await hwProbe.ProbeAsync();
            var preset = ExportPresets.GetAvailablePresets(probe.Hardware)
                .First(p => p.Width == 1280);

            string outMp4 = Path.Combine(tempRoot, "export_10min.mp4");
            string appRoot = Path.Combine(tempRoot, "appdata");
            int progressCount = 0;
            var sw = Stopwatch.StartNew();
            int rc = await ExportWorkerRunner.ExecuteAsync(
                new ExportJobSpec(Guid.NewGuid(), doc, outMp4, appRoot, preset),
                ev =>
                {
                    if (ev.Kind == "progress")
                        Interlocked.Increment(ref progressCount);
                });
            sw.Stop();
            if (rc != 0 || !File.Exists(outMp4))
            {
                Console.WriteLine("10-min pipe soak FAILED");
                return 1;
            }
            long sizeMb = new FileInfo(outMp4).Length / (1024 * 1024);
            Console.WriteLine($"10-min Export Pipe Soak [{preset.DisplayName}]: Frames=18000, ProgressEvents={progressCount}, WallSec={sw.Elapsed.TotalSeconds:F2}s, EffFps={18000.0 / sw.Elapsed.TotalSeconds:F1}, SizeMB={sizeMb}");
            return progressCount > 0 ? 0 : 2;
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
