using Xunit;

namespace NinjaVideo.Core.Tests;

public class CommandPropertyTests
{
    [Theory]
    [InlineData(42)]
    [InlineData(1337)]
    [InlineData(9001)]
    public void FiveHundredRandomCommands_UndoAll_RestoresExactOriginalDocument(int seed)
    {
        var rng = new Random(seed);
        var baseDoc = CreateSeededDocument();
        var stack = new CommandStack(baseDoc);
        var fps = baseDoc.Settings.Fps;

        int executed = 0;
        int attempts = 0;
        while (executed < 500 && attempts < 5000)
        {
            attempts++;
            var cmd = GenerateRandomValidCommand(rng, stack.Document, fps);
            if (cmd is null) continue;

            try
            {
                stack.Execute(cmd);
                var errors = TimelineInvariants.Validate(stack.Document);
                Assert.Empty(errors);
                executed++;
            }
            catch (InvalidOperationException)
            {
                // Expected when a random edit fails handle/bounds validation; document must remain unchanged and valid.
                Assert.Empty(TimelineInvariants.Validate(stack.Document));
            }
        }

        Assert.Equal(500, executed);
        Assert.Equal(500, stack.UndoCount);

        for (int i = 0; i < 500; i++)
        {
            stack.Undo();
            Assert.Empty(TimelineInvariants.Validate(stack.Document));
        }

        Assert.False(stack.CanUndo);
        Assert.Equal(500, stack.RedoCount);
        Assert.Equal(baseDoc, stack.Document);

        // Redo all 500 and undo again to verify redo symmetry
        for (int i = 0; i < 500; i++)
        {
            stack.Redo();
            Assert.Empty(TimelineInvariants.Validate(stack.Document));
        }
        for (int i = 0; i < 500; i++)
        {
            stack.Undo();
        }
        Assert.Equal(baseDoc, stack.Document);
    }

    [Fact]
    public void Transaction_CommitCollapsesToSingleUndo_AndCancelRestoresExactPreDragState()
    {
        var doc = CreateSeededDocument();
        var stack = new CommandStack(doc);
        var fps = doc.Settings.Fps;
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var vAsset = doc.Assets.First(a => a.Kind == MediaKind.Video);

        var clipId = Guid.NewGuid();
        stack.Execute(new AddClipCommand(new Clip(
            clipId, vAsset.Id, v1, TimeCode.FromFrames(30, fps), TimeCode.FromFrames(90, fps),
            TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        var beforeDrag = stack.Document;
        long beforeVersion = stack.PublishedSnapshot.Version;

        // Drag transaction -> cancel (ESC)
        stack.BeginTransaction("Drag clip");
        stack.Execute(new MoveClipCommand(clipId, v1, TimeCode.FromFrames(60, fps)));
        stack.Execute(new MoveClipCommand(clipId, v1, TimeCode.FromFrames(120, fps)));
        Assert.True(stack.PublishedSnapshot.Version > beforeVersion); // Live preview updated
        Assert.NotEqual(beforeDrag, stack.Document);

        stack.CancelTransaction();
        Assert.False(stack.IsInTransaction);
        Assert.Equal(beforeDrag, stack.Document);
        Assert.Equal(1, stack.UndoCount);

        // Drag transaction -> commit -> single undo step
        stack.BeginTransaction("Drag clip");
        stack.Execute(new MoveClipCommand(clipId, v1, TimeCode.FromFrames(45, fps)));
        stack.Execute(new MoveClipCommand(clipId, v1, TimeCode.FromFrames(90, fps)));
        stack.CommitTransaction();

        Assert.Equal(2, stack.UndoCount);
        Assert.Equal(TimeCode.FromFrames(90, fps), stack.Document.Clips.Single(c => c.Id == clipId).TrackStart);

        stack.Undo();
        Assert.Equal(beforeDrag, stack.Document);
    }

    [Fact]
    public void ImageClips_AreExemptFromDurationBounds_AndHaveInfiniteTransitionHandles()
    {
        var doc = CreateSeededDocument();
        var stack = new CommandStack(doc);
        var fps = doc.Settings.Fps;
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var imgAsset = doc.Assets.First(a => a.Kind == MediaKind.Image);

        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();

        // Image asset has Duration=0, yet any positive clip length is valid and handles are infinite.
        stack.Execute(new AddClipCommand(new Clip(
            leftId, imgAsset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(120, fps),
            TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        stack.Execute(new AddClipCommand(new Clip(
            rightId, imgAsset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(120, fps),
            TimeCode.FromFrames(120, fps), 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        stack.Execute(new AddTransitionCommand(new Transition(
            Guid.NewGuid(), v1, leftId, rightId, TransitionType.CrossFade, TimeCode.FromFrames(30, fps))));

        Assert.Empty(TimelineInvariants.Validate(stack.Document));
        Assert.Single(stack.Document.Transitions);
    }

    [Fact]
    public void CommandStack_CapsHistoryAt500Entries()
    {
        var doc = CreateSeededDocument();
        var stack = new CommandStack(doc);
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;

        for (int i = 0; i < 550; i++)
        {
            stack.Execute(new SetTrackPropsCommand(v1, 0.5 + (i % 10) * 0.05, i % 2 == 0, false, 72));
        }

        Assert.Equal(CommandStack.MaxEntries, stack.UndoCount);
    }

    private static TimelineDocument CreateSeededDocument()
    {
        var baseDoc = TimelineDocument.CreateDefault();
        var fps = baseDoc.Settings.Fps;

        var videoAsset = new MediaAsset(
            Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"),
            MediaKind.Video,
            "/media/video.mp4",
            "10000-1",
            TimeCode.FromFrames(1800, fps), // 60 s
            Rational.Fps30,
            1920, 1080, 0, "bt709");

        var audioAsset = new MediaAsset(
            Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002"),
            MediaKind.Audio,
            "/media/music.wav",
            "20000-2",
            TimeCode.FromFrames(1800, fps),
            Rational.Fps30,
            0, 0, 0, "bt709");

        var imageAsset = new MediaAsset(
            Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003"),
            MediaKind.Image,
            "/media/still.png",
            "30000-3",
            TimeCode.Zero,
            Rational.Fps30,
            1920, 1080, 0, "bt709");

        return baseDoc with
        {
            Assets = [videoAsset, audioAsset, imageAsset]
        };
    }

    private static ITimelineCommand? GenerateRandomValidCommand(Random rng, TimelineDocument doc, Rational fps)
    {
        var videoTracks = doc.Tracks.Where(t => t.Kind == TrackKind.Video).ToList();
        var audioTracks = doc.Tracks.Where(t => t.Kind == TrackKind.Audio).ToList();

        int op = doc.Clips.Length == 0 ? 0 : rng.Next(10);
        switch (op)
        {
            case 0: // AddClip
            {
                var asset = doc.Assets[rng.Next(doc.Assets.Length)];
                var track = asset.Kind == MediaKind.Audio
                    ? audioTracks[rng.Next(audioTracks.Count)]
                    : videoTracks[rng.Next(videoTracks.Count)];

                long lenFrames = rng.Next(15, 180);
                long maxStartSrc = asset.Kind == MediaKind.Image ? 0 : Math.Max(0, asset.Duration.TotalFrames(fps) - lenFrames);
                long srcInFrames = asset.Kind == MediaKind.Image ? 0 : rng.NextInt64(0, maxStartSrc + 1);
                long trackStartFrames = rng.Next(0, 600);

                return new AddClipCommand(new Clip(
                    Guid.NewGuid(),
                    asset.Id,
                    track.Id,
                    TimeCode.FromFrames(srcInFrames, fps),
                    TimeCode.FromFrames(lenFrames, fps),
                    TimeCode.FromFrames(trackStartFrames, fps),
                    1.0,
                    TimeCode.Zero,
                    TimeCode.Zero,
                    false));
            }
            case 1: // MoveClip
            {
                var clip = doc.Clips[rng.Next(doc.Clips.Length)];
                var asset = doc.Assets.First(a => a.Id == clip.AssetId);
                var currentTrack = doc.Tracks.First(t => t.Id == clip.TrackId);
                var candidateTracks = currentTrack.Kind == TrackKind.Audio ? audioTracks : videoTracks;
                var targetTrack = candidateTracks[rng.Next(candidateTracks.Count)];
                bool ripple = rng.Next(2) == 0 && targetTrack.Id == clip.TrackId;
                var newStart = TimeCode.FromFrames(rng.Next(0, 600), fps);
                return new MoveClipCommand(clip.Id, targetTrack.Id, newStart, ripple);
            }
            case 2: // TrimClip
            {
                var clip = doc.Clips[rng.Next(doc.Clips.Length)];
                bool left = rng.Next(2) == 0;
                bool ripple = rng.Next(2) == 0;
                int deltaFrames = rng.Next(-20, 21);
                return new TrimClipCommand(clip.Id, left, TimeCode.FromFrames(deltaFrames, fps), ripple);
            }
            case 3: // SplitClip
            {
                var splittable = doc.Clips.Where(c => c.Length.TotalFrames(fps) >= 4).ToList();
                if (splittable.Count == 0) return null;
                var clip = splittable[rng.Next(splittable.Count)];
                long frames = clip.Length.TotalFrames(fps);
                long splitOffset = rng.NextInt64(1, frames);
                return new SplitClipCommand(clip.Id, clip.TrackStart + TimeCode.FromFrames(splitOffset, fps), Guid.NewGuid());
            }
            case 4: // DeleteClip
            {
                var clip = doc.Clips[rng.Next(doc.Clips.Length)];
                return new DeleteClipCommand(clip.Id, Ripple: rng.Next(2) == 0);
            }
            case 5: // SetClipProps
            {
                var clip = doc.Clips[rng.Next(doc.Clips.Length)];
                long lenFrames = clip.Length.TotalFrames(fps);
                long fadeIn = rng.NextInt64(0, Math.Max(1, lenFrames / 3));
                long fadeOut = rng.NextInt64(0, Math.Max(1, lenFrames / 3));
                return new SetClipPropsCommand(
                    clip.Id,
                    Math.Round(rng.NextDouble() * 1.4, 2),
                    TimeCode.FromFrames(fadeIn, fps),
                    TimeCode.FromFrames(fadeOut, fps),
                    rng.Next(2) == 0);
            }
            case 6: // DetachAudio
            {
                var candidates = doc.Clips.Where(c =>
                {
                    var asset = doc.Assets.First(a => a.Id == c.AssetId);
                    var track = doc.Tracks.First(t => t.Id == c.TrackId);
                    return asset.Kind == MediaKind.Video && track.Kind == TrackKind.Video && !c.MuteSourceAudio;
                }).ToList();
                if (candidates.Count == 0 || audioTracks.Count == 0) return null;
                var vClip = candidates[rng.Next(candidates.Count)];
                return new DetachAudioCommand(vClip.Id, Guid.NewGuid(), audioTracks[rng.Next(audioTracks.Count)].Id);
            }
            case 7: // AddTransition on an adjacent pair
            {
                for (int i = 1; i < doc.Clips.Length; i++)
                {
                    var left = doc.Clips[i - 1];
                    var right = doc.Clips[i];
                    if (left.TrackId == right.TrackId && left.TrackEnd == right.TrackStart)
                    {
                        var track = doc.Tracks.First(t => t.Id == left.TrackId);
                        var type = track.Kind == TrackKind.Audio
                            ? TransitionType.CrossFade
                            : (TransitionType)rng.Next(5);
                        return new AddTransitionCommand(new Transition(
                            Guid.NewGuid(),
                            left.TrackId,
                            left.Id,
                            right.Id,
                            type,
                            TimeCode.FromFrames(10, fps)));
                    }
                }
                return null;
            }
            case 8: // RemoveTransition or SetTransition
            {
                if (doc.Transitions.Length == 0) return null;
                var tr = doc.Transitions[rng.Next(doc.Transitions.Length)];
                return rng.Next(2) == 0
                    ? new RemoveTransitionCommand(tr.Id)
                    : new SetTransitionCommand(tr.Id, TransitionType.CrossFade, TimeCode.FromFrames(6, fps));
            }
            default: // SetTrackProps
            {
                var track = doc.Tracks[rng.Next(doc.Tracks.Length)];
                return new SetTrackPropsCommand(
                    track.Id,
                    Math.Round(0.5 + rng.NextDouble(), 2),
                    rng.Next(2) == 0,
                    rng.Next(2) == 0,
                    track.HeightPx);
            }
        }
    }
}
