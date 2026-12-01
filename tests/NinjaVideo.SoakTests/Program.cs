using NinjaVideo.Core;

namespace NinjaVideo.SoakTests;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--save-loop")
        {
            return RunSaveLoop(args[1]);
        }

        Console.WriteLine($"NinjaVideo SoakTests harness (M0 scaffold) — Flicks/s={TimeCode.FlicksPerSecond}");
        return 0;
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
}
