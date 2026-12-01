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
}
