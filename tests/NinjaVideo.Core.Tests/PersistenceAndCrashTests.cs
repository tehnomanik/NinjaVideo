using System.Diagnostics;
using Xunit;

namespace NinjaVideo.Core.Tests;

public class PersistenceAndCrashTests : IDisposable
{
    private readonly string _tempRoot;

    public PersistenceAndCrashTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "NinjaVideoTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void SaveLoadRoundtrip_IsByteStableForUnchangedDocument()
    {
        var doc = BuildSampleProject();
        // Runtime-only fields must not affect serialized bytes
        var docWithRuntimeState = doc with
        {
            Assets = [doc.Assets[0] with { State = AssetState.ReadyWithProxy, ProxyProgressPercent = 100, ErrorSummary = "transient" }]
        };

        string path1 = Path.Combine(_tempRoot, "project1.nvp");
        string path2 = Path.Combine(_tempRoot, "project2.nvp");

        ProjectSerializer.SaveProject(path1, docWithRuntimeState);
        var (loaded, _, _) = ProjectSerializer.LoadProjectWithFallback(path1);
        Assert.Equal(doc, loaded);

        ProjectSerializer.SaveProject(path2, loaded);

        byte[] bytes1 = File.ReadAllBytes(path1);
        byte[] bytes2 = File.ReadAllBytes(path2);
        Assert.Equal(bytes1, bytes2);
    }

    [Fact]
    public void CorruptPrimary_FallsBackToBakOrAutosave()
    {
        var doc1 = BuildSampleProject();
        string projectPath = Path.Combine(_tempRoot, "fallback.nvp");
        ProjectSerializer.SaveProject(projectPath, doc1);

        // Second save rotates doc1 into fallback.nvp.bak
        var fps = doc1.Settings.Fps;
        var v1 = doc1.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var asset = doc1.Assets.First();
        var doc2 = new AddClipCommand(new Clip(
            Guid.NewGuid(), asset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(30, fps),
            TimeCode.FromFrames(120, fps), 1.0, TimeCode.Zero, TimeCode.Zero, false)).Apply(doc1);

        ProjectSerializer.SaveProject(projectPath, doc2);
        Assert.True(File.Exists(projectPath + ".bak"));

        // Corrupt primary project file
        File.WriteAllText(projectPath, "{ truncated invalid json ");

        var (recovered, _, loadedFrom) = ProjectSerializer.LoadProjectWithFallback(projectPath);
        Assert.Equal(projectPath + ".bak", loadedFrom);
        Assert.Equal(doc1, recovered);
    }

    [Fact]
    public void CommandJournal_ReplaysForwardAndIgnoresPartialTrailingLine()
    {
        string projectPath = Path.Combine(_tempRoot, "journaled.nvp");
        var paths = new AppDataPaths(Path.Combine(_tempRoot, "appdata"));
        var fps = Rational.Fps30;

        TimelineDocument expectedDoc;
        using (var session = new ProjectSession(paths))
        {
            var asset = new MediaAsset(
                Guid.NewGuid(), MediaKind.Video, "/media/a.mp4", "111-222",
                TimeCode.FromSeconds(30), fps, 1920, 1080, 0, "bt709");
            session.Commands.Execute(new AddAssetCommand(asset));
            session.SaveProject(projectPath);

            var v1 = session.Document.Tracks.First(t => t.Kind == TrackKind.Video).Id;
            session.Commands.Execute(new AddClipCommand(new Clip(
                Guid.NewGuid(), asset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(60, fps),
                TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));
            expectedDoc = session.Document;
        }

        // Simulate crash mid-write of a trailing journal line
        File.AppendAllText(projectPath + ".journal", "{\"kind\":\"cmd\",\"seq\":99,\"command\":{\"$type\":\"broken");

        using var reopened = new ProjectSession(paths);
        var result = reopened.OpenProject(projectPath);

        Assert.Equal(1, result.ReplayedCommands);
        Assert.Null(result.Warning);
        Assert.Equal(expectedDoc, reopened.Document);
    }

    [Fact]
    public void Undo_ThenCrash_ReopenDoesNotResurrectUndoneEdit()
    {
        string projectPath = Path.Combine(_tempRoot, "undo_crash.nvp");
        var paths = new AppDataPaths(Path.Combine(_tempRoot, "undo_appdata"));
        var fps = Rational.Fps30;

        using (var session = new ProjectSession(paths))
        {
            var asset = new MediaAsset(
                Guid.NewGuid(), MediaKind.Video, "/media/a.mp4", "111-222",
                TimeCode.FromSeconds(30), fps, 1920, 1080, 0, "bt709");
            session.Commands.Execute(new AddAssetCommand(asset));
            session.SaveProject(projectPath);

            var v1 = session.Document.Tracks.First(t => t.Kind == TrackKind.Video).Id;
            session.Commands.Execute(new AddClipCommand(new Clip(
                Guid.NewGuid(), asset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(60, fps),
                TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));
            Assert.Single(session.Document.Clips);

            session.Commands.Undo();
            Assert.Empty(session.Document.Clips);
        }

        using var reopened = new ProjectSession(paths);
        var result = reopened.OpenProject(projectPath);

        Assert.Null(result.Warning);
        Assert.Empty(reopened.Document.Clips);
    }

    [Fact]
    public void UndoRedo_ThenCrash_ReopenAppliesOnceWithoutBricking()
    {
        string projectPath = Path.Combine(_tempRoot, "undoredo_crash.nvp");
        var paths = new AppDataPaths(Path.Combine(_tempRoot, "undoredo_appdata"));
        var trackId = Guid.NewGuid();
        TimelineDocument expectedDoc;

        using (var session = new ProjectSession(paths))
        {
            session.SaveProject(projectPath);

            session.Commands.Execute(new AddTrackCommand(
                new Track(trackId, TrackKind.Video, "V2", 1.0, false, false, 72)));
            session.Commands.Undo();
            session.Commands.Redo();
            expectedDoc = session.Document;
        }

        using var reopened = new ProjectSession(paths);
        var result = reopened.OpenProject(projectPath);

        Assert.Null(result.Warning);
        Assert.Equal(expectedDoc, reopened.Document);
        Assert.Single(reopened.Document.Tracks.Where(t => t.Id == trackId));
    }

    [Fact]
    public void PoisonedJournal_DegradesGracefullyToBaseDocument_AndRewritesJournal()
    {
        string projectPath = Path.Combine(_tempRoot, "poisoned.nvp");
        var paths = new AppDataPaths(Path.Combine(_tempRoot, "poisoned_appdata"));
        TimelineDocument baseDoc;

        using (var session = new ProjectSession(paths))
        {
            session.SaveProject(projectPath);
            baseDoc = session.Document;
        }

        // Inject a duplicate AddTrack that would throw on second Apply
        var journal = new CommandJournal(projectPath + ".journal");
        var dupTrack = new Track(Guid.NewGuid(), TrackKind.Video, "V2", 1.0, false, false, 72);
        journal.AppendCommand(new AddTrackCommand(dupTrack));
        journal.AppendCommand(new AddTrackCommand(dupTrack));

        using var reopened = new ProjectSession(paths);
        var result = reopened.OpenProject(projectPath);

        Assert.NotNull(result.Warning);
        Assert.Equal(0, result.ReplayedCommands);
        Assert.Equal(baseDoc, reopened.Document);

        // Next open must succeed cleanly with the reset journal
        using var secondOpen = new ProjectSession(paths);
        var secondResult = secondOpen.OpenProject(projectPath);
        Assert.Null(secondResult.Warning);
        Assert.Equal(baseDoc, secondOpen.Document);
    }

    [Fact]
    public void NewerAutosave_BeatsOlderBackup_WhenPrimaryCorrupt()
    {
        string projectPath = Path.Combine(_tempRoot, "ordering.nvp");
        var doc1 = BuildSampleProject();
        var doc2 = doc1 with
        {
            Tracks = doc1.Tracks.Add(new Track(Guid.NewGuid(), TrackKind.Audio, "A3", 1.0, false, false, 56))
        };

        // Write older .bak, then newer .autosave-1.nvp, then corrupt primary
        ProjectSerializer.SaveProject(projectPath, doc1);
        ProjectSerializer.SaveProject(projectPath, doc2); // doc1 is now in .bak
        File.SetLastWriteTimeUtc(projectPath + ".bak", DateTime.UtcNow.AddMinutes(-5));

        string autosavePath = Path.Combine(_tempRoot, "ordering.autosave-1.nvp");
        AtomicFile.WriteAllBytesAtomic(autosavePath, ProjectSerializer.SerializeToUtf8Bytes(doc2));
        File.SetLastWriteTimeUtc(autosavePath, DateTime.UtcNow);

        File.WriteAllText(projectPath, "{ corrupted");

        var (loaded, _, loadedFrom) = ProjectSerializer.LoadProjectWithFallback(projectPath);
        Assert.Equal(autosavePath, loadedFrom);
        Assert.Equal(doc2, loaded);
    }

    [Fact]
    public void UnsavedProject_ScratchAutosave_SurvivesForCrashRecovery()
    {
        var paths = new AppDataPaths(Path.Combine(_tempRoot, "unsaved_appdata"));
        var stack = new CommandStack(TimelineDocument.CreateDefault());
        TimelineDocument dirtyDoc;

        using (var autosave = new AutosaveManager(stack, TimeSpan.FromMinutes(10), paths))
        {
            stack.Execute(new AddTrackCommand(new Track(Guid.NewGuid(), TrackKind.Video, "V2", 1.0, false, false, 72)));
            dirtyDoc = stack.Document;
            Assert.True(autosave.TryAutosaveNow(out string? scratchPath));
            Assert.NotNull(scratchPath);
            Assert.True(File.Exists(scratchPath));
        }

        // Simulate startup after hard kill (ClearUnsavedScratchAutosaves wasn't called)
        var recovery = new CrashRecoveryService(paths);
        var pending = recovery.CheckPendingRecovery();
        Assert.NotNull(pending);

        var restored = recovery.LoadRecoveryDocument(pending!);
        Assert.Equal(dirtyDoc, restored);

        recovery.ClearPendingRecovery();
        Assert.Null(recovery.CheckPendingRecovery());
    }

    [Fact]
    public void CrashRecoveryService_RecordsAndRestoresCrashSnapshot()
    {
        var paths = new AppDataPaths(Path.Combine(_tempRoot, "crash_appdata"));
        var service = new CrashRecoveryService(paths);
        var doc = BuildSampleProject();

        var info = service.RecordCrash(new InvalidOperationException("Boom"), doc, "C:\\temp\\test.nvp");
        Assert.True(File.Exists(info.LogPath));

        var pending = service.CheckPendingRecovery();
        Assert.NotNull(pending);

        var restored = service.LoadRecoveryDocument(pending!);
        Assert.Equal(doc, restored);

        service.ClearPendingRecovery();
        Assert.Null(service.CheckPendingRecovery());
    }

    [Fact]
    public async Task KillMinus9Harness_InjectedDuringSaveAndAutosave_AlwaysReopensValidProject()
    {
        string soakDll = Path.Combine(AppContext.BaseDirectory, "NinjaVideo.SoakTests.dll");
        Assert.True(File.Exists(soakDll), $"Expected SoakTests harness at {soakDll}");

        var rng = new Random(2026);
        string harnessDir = Path.Combine(_tempRoot, "kill_harness");
        Directory.CreateDirectory(harnessDir);
        string projectPath = Path.Combine(harnessDir, "live.nvp");
        string appDataRoot = Path.Combine(harnessDir, "appdata");

        for (int iteration = 0; iteration < 12; iteration++)
        {
            var psi = new ProcessStartInfo("dotnet", $"exec \"{soakDll}\" --save-loop \"{projectPath}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi)!;

            // Wait until the first project save exists, then inject a hard kill at a random point
            var waitStart = Stopwatch.StartNew();
            while (!File.Exists(projectPath) && waitStart.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(15);
            }
            Assert.True(File.Exists(projectPath), $"Harness failed to create initial project on iteration {iteration}.");

            await Task.Delay(rng.Next(20, 140));
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                await proc.WaitForExitAsync();
            }

            // Reopen after kill -9: must ALWAYS succeed and produce a valid document!
            using var verifySession = new ProjectSession(new AppDataPaths(appDataRoot));
            var result = verifySession.OpenProject(projectPath);
            Assert.True(File.Exists(result.LoadedFrom));
            Assert.Empty(TimelineInvariants.Validate(verifySession.Document));
        }
    }

    private static TimelineDocument BuildSampleProject()
    {
        var doc = TimelineDocument.CreateDefault();
        var fps = doc.Settings.Fps;
        var asset = new MediaAsset(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            MediaKind.Video,
            "/media/clip.mp4",
            "50000-999999",
            TimeCode.FromFrames(600, fps),
            fps,
            1080, 1920, 90, "bt709");

        doc = new AddAssetCommand(asset).Apply(doc);
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        doc = new AddClipCommand(new Clip(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            asset.Id, v1, TimeCode.FromFrames(30, fps), TimeCode.FromFrames(60, fps),
            TimeCode.Zero, 0.85, TimeCode.FromFrames(5, fps), TimeCode.FromFrames(5, fps), false)).Apply(doc);
        return doc;
    }
}
