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

    [Fact]
    public void PreviewInTransaction_AvoidsCumulativeRippleDrift_CommitsAsSingleUndo_AndCancelsCleanly()
    {
        var doc = CreateSeededDocument();
        var stack = new CommandStack(doc);
        var fps = doc.Settings.Fps;
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var vAsset = doc.Assets.First(a => a.Kind == MediaKind.Video);

        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        stack.Execute(new AddClipCommand(new Clip(
            c1, vAsset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(60, fps),
            TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));
        stack.Execute(new AddClipCommand(new Clip(
            c2, vAsset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(60, fps),
            TimeCode.FromFrames(90, fps), 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        var preDrag = stack.Document;

        // Drag clip 1 with ripple right, then back to start -> neighbor c2 must return cleanly without drift
        stack.BeginTransaction("Ripple drag");
        stack.PreviewInTransaction(new MoveClipCommand(c1, v1, TimeCode.FromFrames(30, fps), Ripple: true));
        Assert.Equal(TimeCode.FromFrames(120, fps), stack.Document.Clips.Single(c => c.Id == c2).TrackStart);

        stack.PreviewInTransaction(new MoveClipCommand(c1, v1, TimeCode.Zero, Ripple: true));
        Assert.Equal(TimeCode.FromFrames(90, fps), stack.Document.Clips.Single(c => c.Id == c2).TrackStart);

        // ESC mid-drag restores exact pre-drag document
        stack.PreviewInTransaction(new MoveClipCommand(c1, v1, TimeCode.FromFrames(45, fps), Ripple: true));
        stack.CancelTransaction();
        Assert.Equal(preDrag, stack.Document);
        Assert.Equal(2, stack.UndoCount);

        // New drag commit collapses to 1 undo entry
        stack.BeginTransaction("Trim clip");
        stack.PreviewInTransaction(new TrimClipCommand(c1, TrimLeftEdge: false, TimeCode.FromFrames(-15, fps), Ripple: true));
        stack.PreviewInTransaction(new TrimClipCommand(c1, TrimLeftEdge: false, TimeCode.FromFrames(-30, fps), Ripple: true));
        stack.CommitTransaction();

        Assert.Equal(3, stack.UndoCount);
        Assert.Equal(TimeCode.FromFrames(30, fps), stack.Document.Clips.Single(c => c.Id == c1).Length);
        Assert.Equal(TimeCode.FromFrames(60, fps), stack.Document.Clips.Single(c => c.Id == c2).TrackStart);

        stack.Undo();
        Assert.Equal(preDrag, stack.Document);
    }

    [Fact]
    public void RandomM3Edits_SaveAndReload_PreservesExactDocumentAndInvariants()
    {
        var rng = new Random(2026);
        var stack = new CommandStack(CreateSeededDocument());
        var fps = stack.Document.Settings.Fps;

        for (int i = 0; i < 200; i++)
        {
            var cmd = GenerateRandomValidCommand(rng, stack.Document, fps);
            if (cmd is null) continue;
            try
            {
                stack.Execute(cmd);
                Assert.Empty(TimelineInvariants.Validate(stack.Document));
            }
            catch (InvalidOperationException)
            {
                Assert.Empty(TimelineInvariants.Validate(stack.Document));
            }
        }

        string tempFile = Path.Combine(Path.GetTempPath(), $"nv-m3-roundtrip-{Guid.NewGuid():N}.nvp");
        try
        {
            ProjectSerializer.SaveProject(tempFile, stack.Document);
            var (loaded, _, _) = ProjectSerializer.LoadProjectWithFallback(tempFile);
            Assert.Empty(TimelineInvariants.Validate(loaded));
            Assert.Equal(
                ProjectSerializer.SerializeToUtf8Bytes(stack.Document),
                ProjectSerializer.SerializeToUtf8Bytes(loaded));
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void TwoHundredClipTimeline_SnapAndLiveTransactionPreview_CompletesUnderBudget()
    {
        var doc = CreateSeededDocument();
        var stack = new CommandStack(doc);
        var fps = doc.Settings.Fps;
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var vAsset = doc.Assets.First(a => a.Kind == MediaKind.Video);

        Guid? lastClip = null;
        for (int i = 0; i < 200; i++)
        {
            var id = Guid.NewGuid();
            lastClip = id;
            stack.Execute(new AddClipCommand(new Clip(
                id, vAsset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(30, fps),
                TimeCode.FromFrames(i * 30L, fps), 1.0, TimeCode.Zero, TimeCode.Zero, false)));
        }

        Assert.Equal(200, stack.Document.Clips.Length);
        var edges = stack.Document.Clips.SelectMany(c => new[] { c.TrackStart, c.TrackEnd }).ToArray();
        var threshold = TimeCode.FromFrames(4, fps);

        stack.BeginTransaction("Drag on 200-clip timeline");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 60; i++)
        {
            var target = TimeCode.FromFrames(6000 + i, fps);
            var snapped = TimelineSnapping.Snap(target, edges, threshold);
            stack.PreviewInTransaction(new MoveClipCommand(lastClip!.Value, v1, snapped.SnappedTime, Ripple: false));
        }
        sw.Stop();
        stack.CommitTransaction();

        double avgMs = sw.Elapsed.TotalMilliseconds / 60.0;
        Assert.True(avgMs < 5.0, $"Expected 200-clip snap + live transaction preview < 5.0 ms/op, got {avgMs:F2} ms");
    }

    [Fact]
    public void DetachedAudioClip_CanMoveHorizontallyAndAcrossAudioTracks()
    {
        var doc = CreateSeededDocument();
        var stack = new CommandStack(doc);
        var fps = doc.Settings.Fps;
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var a1 = doc.Tracks.First(t => t.Kind == TrackKind.Audio).Id;
        var a2 = doc.Tracks.Last(t => t.Kind == TrackKind.Audio).Id;
        var vAsset = doc.Assets.First(a => a.Kind == MediaKind.Video);

        var vClipId = Guid.NewGuid();
        var aClipId = Guid.NewGuid();
        stack.Execute(new AddClipCommand(new Clip(
            vClipId, vAsset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(90, fps),
            TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        stack.Execute(new DetachAudioCommand(vClipId, aClipId, a1));

        // Move horizontally on A1, then move to A2
        stack.Execute(new MoveClipCommand(aClipId, a1, TimeCode.FromFrames(60, fps)));
        Assert.Equal(TimeCode.FromFrames(60, fps), stack.Document.Clips.Single(c => c.Id == aClipId).TrackStart);
        Assert.Empty(TimelineInvariants.Validate(stack.Document));

        stack.Execute(new MoveClipCommand(aClipId, a2, TimeCode.FromFrames(120, fps)));
        var moved = stack.Document.Clips.Single(c => c.Id == aClipId);
        Assert.Equal(a2, moved.TrackId);
        Assert.Equal(TimeCode.FromFrames(120, fps), moved.TrackStart);
        Assert.Empty(TimelineInvariants.Validate(stack.Document));

        stack.Undo();
        Assert.Equal(a1, stack.Document.Clips.Single(c => c.Id == aClipId).TrackId);
    }

    [Fact]
    public void RemoveTrackCommand_RemovesAddedTrackAndRestoresOnUndo_WhileProtectingLastTrackOfKind()
    {
        var doc = CreateSeededDocument();
        var stack = new CommandStack(doc);
        var fps = doc.Settings.Fps;
        var vAsset = doc.Assets.First(a => a.Kind == MediaKind.Video);

        var v2 = new Track(Guid.NewGuid(), TrackKind.Video, "V2", 1.0, false, false, 72);
        stack.Execute(new AddTrackCommand(v2));
        Assert.Equal(2, stack.Document.Tracks.Count(t => t.Kind == TrackKind.Video));

        var v2ClipId = Guid.NewGuid();
        stack.Execute(new AddClipCommand(new Clip(
            v2ClipId, vAsset.Id, v2.Id, TimeCode.Zero, TimeCode.FromFrames(30, fps),
            TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        stack.Execute(new RemoveTrackCommand(v2.Id));
        Assert.DoesNotContain(stack.Document.Tracks, t => t.Id == v2.Id);
        Assert.DoesNotContain(stack.Document.Clips, c => c.Id == v2ClipId);
        Assert.Empty(TimelineInvariants.Validate(stack.Document));

        // Undo restores V2 and its clip
        stack.Undo();
        Assert.Contains(stack.Document.Tracks, t => t.Id == v2.Id);
        Assert.Contains(stack.Document.Clips, c => c.Id == v2ClipId);

        // Removing the only remaining Video track (V1) must fail
        var v1Id = stack.Document.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        stack.Execute(new RemoveTrackCommand(v2.Id));
        Assert.Throws<InvalidOperationException>(() => stack.Execute(new RemoveTrackCommand(v1Id)));
    }

    [Fact]
    public void TransitionHandles_MissingHandleRejection_ProducesActionableMessages_AndPreservesReferentialIntegrity()
    {
        var doc = CreateSeededDocument();
        var stack = new CommandStack(doc);
        var fps = doc.Settings.Fps;
        var v1 = doc.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var a1 = doc.Tracks.First(t => t.Kind == TrackKind.Audio).Id;
        var vAsset = doc.Assets.First(a => a.Kind == MediaKind.Video); // 1800 frames
        var aAsset = doc.Assets.First(a => a.Kind == MediaKind.Audio);

        var leftId = Guid.NewGuid();
        var rightId = Guid.NewGuid();
        // Left ends right at asset duration (0 tail handle!); right starts at SourceIn = 0 (0 head handle!)
        stack.Execute(new AddClipCommand(new Clip(
            leftId, vAsset.Id, v1, TimeCode.FromFrames(1740, fps), TimeCode.FromFrames(60, fps),
            TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));
        stack.Execute(new AddClipCommand(new Clip(
            rightId, vAsset.Id, v1, TimeCode.Zero, TimeCode.FromFrames(60, fps),
            TimeCode.FromFrames(60, fps), 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        var trNoTail = new Transition(Guid.NewGuid(), v1, leftId, rightId, TransitionType.CrossFade, TimeCode.FromFrames(20, fps));
        var exTail = Assert.Throws<InvalidOperationException>(() => stack.Execute(new AddTransitionCommand(trNoTail)));
        Assert.Contains("before the cut", exTail.Message);

        // Give left clip plenty of tail handle (trim right edge back to end at frame 1700), keep right head handle = 0
        stack.Execute(new TrimClipCommand(leftId, TrimLeftEdge: false, TimeCode.FromFrames(-20, fps), Ripple: true));
        var trNoHead = new Transition(Guid.NewGuid(), v1, leftId, rightId, TransitionType.CrossFade, TimeCode.FromFrames(20, fps));
        var exHead = Assert.Throws<InvalidOperationException>(() => stack.Execute(new AddTransitionCommand(trNoHead)));
        Assert.Contains("after the cut", exHead.Message);

        // Give right clip 30 frames of head handle -> AddTransition succeeds cleanly
        stack.Execute(new TrimClipCommand(rightId, TrimLeftEdge: true, TimeCode.FromFrames(30, fps), Ripple: false));
        stack.Execute(new MoveClipCommand(rightId, v1, TimeCode.FromFrames(40, fps)));

        var validTr = new Transition(Guid.NewGuid(), v1, leftId, rightId, TransitionType.CrossFade, TimeCode.FromFrames(20, fps));
        stack.Execute(new AddTransitionCommand(validTr));
        Assert.Single(stack.Document.Transitions);

        // Audio track rejects non-CrossFade
        var aL = Guid.NewGuid();
        var aR = Guid.NewGuid();
        stack.Execute(new AddClipCommand(new Clip(aL, aAsset.Id, a1, TimeCode.Zero, TimeCode.FromFrames(60, fps), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));
        stack.Execute(new AddClipCommand(new Clip(aR, aAsset.Id, a1, TimeCode.FromFrames(30, fps), TimeCode.FromFrames(60, fps), TimeCode.FromFrames(60, fps), 1.0, TimeCode.Zero, TimeCode.Zero, false)));
        var badAudioTr = new Transition(Guid.NewGuid(), a1, aL, aR, TransitionType.WipeLeft, TimeCode.FromFrames(16, fps));
        var exAudio = Assert.Throws<InvalidOperationException>(() => stack.Execute(new AddTransitionCommand(badAudioTr)));
        Assert.Contains("Audio tracks only support CrossFade", exAudio.Message);

        // Splitting left clip OUTSIDE transition region [30, 50) at frame 15 preserves & repoints transition to new right clip
        var splitRightId = Guid.NewGuid();
        stack.Execute(new SplitClipCommand(leftId, TimeCode.FromFrames(15, fps), splitRightId));
        var repointedTr = Assert.Single(stack.Document.Transitions);
        Assert.Equal(splitRightId, repointedTr.LeftClipId);
        Assert.Equal(rightId, repointedTr.RightClipId);

        // Extend rightId to [40, 100), split outside [30, 50) at frame 70, add second transition [65, 75), then split middle clip at frame 60
        stack.Execute(new TrimClipCommand(rightId, TrimLeftEdge: false, TimeCode.FromFrames(30, fps), Ripple: false));
        var clip3Id = Guid.NewGuid();
        stack.Execute(new SplitClipCommand(rightId, TimeCode.FromFrames(70, fps), clip3Id));
        Assert.Single(stack.Document.Transitions);

        var secondTr = new Transition(Guid.NewGuid(), v1, rightId, clip3Id, TransitionType.DipToBlack, TimeCode.FromFrames(10, fps));
        stack.Execute(new AddTransitionCommand(secondTr));
        Assert.Equal(2, stack.Document.Transitions.Length);

        var midRightId = Guid.NewGuid();
        stack.Execute(new SplitClipCommand(rightId, TimeCode.FromFrames(60, fps), midRightId));
        Assert.Equal(2, stack.Document.Transitions.Length);
        Assert.Contains(stack.Document.Transitions, t => t.Id == validTr.Id && t.LeftClipId == splitRightId && t.RightClipId == rightId);
        Assert.Contains(stack.Document.Transitions, t => t.Id == secondTr.Id && t.LeftClipId == midRightId && t.RightClipId == clip3Id);

        // Undo splits restores exact original single-transition topology
        stack.Undo(); // undo midRight split
        Assert.Equal(2, stack.Document.Transitions.Length);
        stack.Undo(); // undo secondTr add
        stack.Undo(); // undo clip3 split
        stack.Undo(); // undo right extend
        stack.Undo(); // undo splitRight split
        var restoredTr = Assert.Single(stack.Document.Transitions);
        Assert.Equal(leftId, restoredTr.LeftClipId);

        // Splitting INSIDE transition region [30, 50) at frame 35 removes dependent transition; Undo restores it
        stack.Execute(new SplitClipCommand(leftId, TimeCode.FromFrames(35, fps), Guid.NewGuid()));
        Assert.Empty(stack.Document.Transitions);
        stack.Undo();
        Assert.Single(stack.Document.Transitions);
    }

    [Fact]
    public void CloseGapCommand_And_GainAndEasing_PreserveTransitionsAndRoundtripOnUndo()
    {
        var baseDoc = CreateSeededDocument();
        var stack = new CommandStack(baseDoc);
        var fps = stack.Document.Settings.Fps;
        Guid v1 = stack.Document.Tracks.First(t => t.Kind == TrackKind.Video).Id;
        var vAsset = stack.Document.Assets.First(a => a.Kind == MediaKind.Video);

        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var c3 = Guid.NewGuid();
        stack.Execute(new AddClipCommand(new Clip(c1, vAsset.Id, v1, TimeCode.Zero, TimeCode.FromSeconds(2), TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));
        // Gap [2s, 5s) before c2
        stack.Execute(new AddClipCommand(new Clip(c2, vAsset.Id, v1, TimeCode.FromSeconds(2), TimeCode.FromSeconds(3), TimeCode.FromSeconds(5), 1.0, TimeCode.Zero, TimeCode.Zero, false)));
        stack.Execute(new AddClipCommand(new Clip(c3, vAsset.Id, v1, TimeCode.FromSeconds(5), TimeCode.FromSeconds(3), TimeCode.FromSeconds(8), 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        var tr = new Transition(Guid.NewGuid(), v1, c2, c3, TransitionType.WipeUp, TimeCode.FromSeconds(1), TransitionEasing.Smoothstep);
        stack.Execute(new AddTransitionCommand(tr));

        Assert.Null(TimelineGapHelper.FindEmptyGapAt(stack.Document, v1, TimeCode.FromSeconds(1.0)));
        Assert.Null(TimelineGapHelper.FindEmptyGapAt(stack.Document, v1, TimeCode.FromSeconds(12.0)));
        var gap = TimelineGapHelper.FindEmptyGapAt(stack.Document, v1, TimeCode.FromSeconds(3.5));
        Assert.NotNull(gap);
        Assert.Equal(TimeCode.FromSeconds(2), gap!.Value.GapStart);
        Assert.Equal(TimeCode.FromSeconds(5), gap.Value.GapEnd);

        stack.Execute(new CloseGapCommand(v1, gap.Value.GapStart, gap.Value.GapEnd));
        Assert.Equal(TimeCode.FromSeconds(2), stack.Document.Clips.First(c => c.Id == c2).TrackStart);
        Assert.Equal(TimeCode.FromSeconds(5), stack.Document.Clips.First(c => c.Id == c3).TrackStart);
        var preservedTr = Assert.Single(stack.Document.Transitions);
        Assert.Equal(TransitionType.WipeUp, preservedTr.Type);
        Assert.Equal(TransitionEasing.Smoothstep, preservedTr.Easing);

        stack.Undo();
        Assert.Equal(TimeCode.FromSeconds(5), stack.Document.Clips.First(c => c.Id == c2).TrackStart);
        Assert.Single(stack.Document.Transitions);

        // Gain boost up to 4.0 and SetTransitionCommand Easing round-trip via ProjectSerializer
        stack.Execute(new SetClipPropsCommand(c1, 3.65, TimeCode.Zero, TimeCode.Zero, false));
        stack.Execute(new SetTransitionCommand(tr.Id, TransitionType.WipeDown, TimeCode.FromFrames(20, fps), TransitionEasing.Smoothstep));

        byte[] json = ProjectSerializer.SerializeToUtf8Bytes(stack.Document);
        var reloaded = ProjectSerializer.DeserializeFromUtf8Bytes(json);
        Assert.Equal(3.65, reloaded.Clips.First(c => c.Id == c1).Gain, 3);
        var reloadedTr = Assert.Single(reloaded.Transitions);
        Assert.Equal(TransitionType.WipeDown, reloadedTr.Type);
        Assert.Equal(TransitionEasing.Smoothstep, reloadedTr.Easing);

        // SetClipTransformCommand apply, undo, redo, and round-trip serialization
        stack.Execute(new SetClipTransformCommand(c1, Scale: 1.75, OffsetX: -120.5, OffsetY: 85.0, RotationDegrees: 90.0, Opacity: 0.65, FillFrame: true));
        var tClip = stack.Document.Clips.First(c => c.Id == c1);
        Assert.Equal(1.75, tClip.Scale, 3);
        Assert.Equal(-120.5, tClip.OffsetX, 3);
        Assert.Equal(85.0, tClip.OffsetY, 3);
        Assert.Equal(90.0, tClip.RotationDegrees, 3);
        Assert.Equal(0.65, tClip.Opacity, 3);
        Assert.True(tClip.FillFrame);

        stack.Undo();
        var revertedClip = stack.Document.Clips.First(c => c.Id == c1);
        Assert.Equal(1.0, revertedClip.Scale, 3);
        Assert.Equal(0.0, revertedClip.OffsetX, 3);
        Assert.Equal(1.0, revertedClip.Opacity, 3);
        Assert.False(revertedClip.FillFrame);

        stack.Redo();
        byte[] jsonWithTransform = ProjectSerializer.SerializeToUtf8Bytes(stack.Document);
        var reloadedWithTransform = ProjectSerializer.DeserializeFromUtf8Bytes(jsonWithTransform);
        var rtClip = reloadedWithTransform.Clips.First(c => c.Id == c1);
        Assert.Equal(1.75, rtClip.Scale, 3);
        Assert.Equal(-120.5, rtClip.OffsetX, 3);
        Assert.Equal(85.0, rtClip.OffsetY, 3);
        Assert.Equal(90.0, rtClip.RotationDegrees, 3);
        Assert.Equal(0.65, rtClip.Opacity, 3);
        Assert.True(rtClip.FillFrame);
    }

    [Fact]
    public void AutoHandleTransition_ImageThenUntrimmedVideo_AndTwoUntrimmedVideos_SucceedAndUndoCleanly()
    {
        var baseDoc = CreateSeededDocument();
        var stack = new CommandStack(baseDoc);
        var fps = stack.Document.Settings.Fps;
        var track = stack.Document.Tracks.First(t => t.Kind == TrackKind.Video);
        var vAsset = stack.Document.Assets.First(a => a.Kind == MediaKind.Video);
        var imgAsset = stack.Document.Assets.First(a => a.Kind == MediaKind.Image);

        // Scenario 1: Image (infinite handles) followed by full untrimmed Video (SourceIn = 0)
        var imgId = Guid.NewGuid();
        var vid1Id = Guid.NewGuid();
        stack.Execute(new AddClipCommand(new Clip(
            imgId, imgAsset.Id, track.Id, TimeCode.Zero, TimeCode.FromFrames(120, fps),
            TimeCode.Zero, 1.0, TimeCode.Zero, TimeCode.Zero, false)));
        stack.Execute(new AddClipCommand(new Clip(
            vid1Id, vAsset.Id, track.Id, TimeCode.Zero, vAsset.Duration,
            TimeCode.FromFrames(120, fps), 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        var preImgVidDoc = stack.Document;
        var tr1 = new Transition(Guid.NewGuid(), track.Id, imgId, vid1Id, TransitionType.CrossFade, TimeCode.FromFrames(15, fps));
        var cmd1 = TransitionHandles.BuildAddTransitionWithAutoHandles(
            stack.Document,
            track,
            stack.Document.Clips.First(c => c.Id == imgId),
            stack.Document.Clips.First(c => c.Id == vid1Id),
            tr1);
        stack.Execute(cmd1);

        var updatedVid1 = stack.Document.Clips.First(c => c.Id == vid1Id);
        Assert.Equal(TimeCode.FromFrames(8, fps), updatedVid1.SourceIn);
        Assert.Equal(TimeCode.FromFrames(120, fps), updatedVid1.TrackStart); // remains flush against image
        Assert.Single(stack.Document.Transitions);
        Assert.Empty(TimelineInvariants.Validate(stack.Document));

        // Single undo restores both the auto-trimmed handle and removes the transition
        stack.Undo();
        Assert.Equal(preImgVidDoc, stack.Document);
        stack.Redo();
        Assert.Single(stack.Document.Transitions);

        // Scenario 2: Add a second full untrimmed Video after vid1 and transition vid1 -> vid2 (missing both tail and head handles)
        var vid2Id = Guid.NewGuid();
        var vid1CurrentEnd = stack.Document.Clips.First(c => c.Id == vid1Id).TrackEnd;
        stack.Execute(new AddClipCommand(new Clip(
            vid2Id, vAsset.Id, track.Id, TimeCode.Zero, vAsset.Duration,
            vid1CurrentEnd, 1.0, TimeCode.Zero, TimeCode.Zero, false)));

        var tr2 = new Transition(Guid.NewGuid(), track.Id, vid1Id, vid2Id, TransitionType.WipeLeft, TimeCode.FromFrames(15, fps));
        var cmd2 = TransitionHandles.BuildAddTransitionWithAutoHandles(
            stack.Document,
            track,
            stack.Document.Clips.First(c => c.Id == vid1Id),
            stack.Document.Clips.First(c => c.Id == vid2Id),
            tr2);
        stack.Execute(cmd2);

        var v1After = stack.Document.Clips.First(c => c.Id == vid1Id);
        var v2After = stack.Document.Clips.First(c => c.Id == vid2Id);
        Assert.Equal(v1After.TrackEnd, v2After.TrackStart);
        Assert.True(vAsset.Duration - (v1After.SourceIn + v1After.Length) >= TimeCode.FromFrames(8, fps));
        Assert.Equal(TimeCode.FromFrames(8, fps), v2After.SourceIn);
        Assert.Equal(2, stack.Document.Transitions.Length);
        Assert.Empty(TimelineInvariants.Validate(stack.Document));

        // Scenario 3: Expanding transition beyond 16 frames (e.g. 15f -> 60f) auto-trims additional handles and preserves tr2
        long maxAutoImgVid = TransitionHandles.ComputeMaxAutoHandleFrames(
            stack.Document,
            stack.Document.Clips.First(c => c.Id == imgId),
            v1After);
        Assert.True(maxAutoImgVid >= 120, $"Expected expandable max >= 120 frames, got {maxAutoImgVid}");

        var preExpandDoc = stack.Document;
        var expandCmd = TransitionHandles.BuildSetTransitionWithAutoHandles(
            stack.Document,
            track,
            stack.Document.Clips.First(c => c.Id == imgId),
            v1After,
            tr1.Id,
            TransitionType.CrossFade,
            TimeCode.FromFrames(60, fps),
            TransitionEasing.Smoothstep);
        stack.Execute(expandCmd);

        Assert.Equal(TimeCode.FromFrames(60, fps), stack.Document.Transitions.First(t => t.Id == tr1.Id).Duration);
        Assert.Equal(TimeCode.FromFrames(30, fps), stack.Document.Clips.First(c => c.Id == vid1Id).SourceIn);
        Assert.Equal(2, stack.Document.Transitions.Length); // tr2 remains intact!
        Assert.Empty(TimelineInvariants.Validate(stack.Document));

        stack.Undo();
        Assert.Equal(preExpandDoc, stack.Document);

        // Scenario 4: Transaction preview resize against TransactionBaseDocument avoids cumulative trim drift
        stack.BeginTransaction("Resize transition");
        var txBase = stack.TransactionBaseDocument!;
        stack.PreviewInTransaction(TransitionHandles.BuildSetTransitionWithAutoHandles(
            txBase, track, txBase.Clips.First(c => c.Id == imgId), txBase.Clips.First(c => c.Id == vid1Id),
            tr1.Id, TransitionType.CrossFade, TimeCode.FromFrames(48, fps), TransitionEasing.Linear));
        stack.PreviewInTransaction(TransitionHandles.BuildSetTransitionWithAutoHandles(
            txBase, track, txBase.Clips.First(c => c.Id == imgId), txBase.Clips.First(c => c.Id == vid1Id),
            tr1.Id, TransitionType.CrossFade, TimeCode.FromFrames(30, fps), TransitionEasing.Linear));
        stack.CommitTransaction();

        Assert.Equal(TimeCode.FromFrames(30, fps), stack.Document.Transitions.First(t => t.Id == tr1.Id).Duration);
        Assert.Equal(TimeCode.FromFrames(15, fps), stack.Document.Clips.First(c => c.Id == vid1Id).SourceIn);
        stack.Undo();
        Assert.Equal(preExpandDoc, stack.Document);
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

    [Fact]
    public void SetClipSpeedCommand_ExtremeSlowMoAndTimelapse_SplitDetachUndoAndSerialize()
    {
        var baseDoc = CreateSeededDocument();
        var stack = new CommandStack(baseDoc);
        var fps = stack.Document.Settings.Fps;
        var v1 = stack.Document.Tracks.First(t => t.Kind == TrackKind.Video);
        var a1 = stack.Document.Tracks.First(t => t.Kind == TrackKind.Audio);
        var vAsset = stack.Document.Assets.First(a => a.Kind == MediaKind.Video); // 30s

        var c1Id = Guid.NewGuid();
        var c2Id = Guid.NewGuid();
        stack.Execute(new AddClipCommand(new Clip(
            c1Id, vAsset.Id, v1.Id,
            SourceIn: TimeCode.Zero,
            Length: TimeCode.FromSeconds(2),
            TrackStart: TimeCode.Zero,
            Gain: 1.0, FadeIn: TimeCode.Zero, FadeOut: TimeCode.Zero, MuteSourceAudio: false)));
        stack.Execute(new AddClipCommand(new Clip(
            c2Id, vAsset.Id, v1.Id,
            SourceIn: TimeCode.Zero,
            Length: TimeCode.FromSeconds(2),
            TrackStart: TimeCode.FromSeconds(2),
            Gain: 1.0, FadeIn: TimeCode.Zero, FadeOut: TimeCode.Zero, MuteSourceAudio: false)));

        // Extreme slow-mo 0.05x on 2s source slice -> expands to 40s, shifting c2 cleanly to 40s
        stack.Execute(new SetClipSpeedCommand(c1Id, 0.05, Ripple: true));
        var slowClip = stack.Document.Clips.First(c => c.Id == c1Id);
        var pushedC2 = stack.Document.Clips.First(c => c.Id == c2Id);
        Assert.Equal(0.05, slowClip.EffectiveSpeed, 3);
        Assert.Equal(TimeCode.FromSeconds(40), slowClip.Length);
        Assert.Equal(TimeCode.FromSeconds(40), pushedC2.TrackStart);

        // Undo brings back 1x (2s) and c2 back to 2s
        stack.Undo();
        Assert.Equal(1.0, stack.Document.Clips.First(c => c.Id == c1Id).EffectiveSpeed, 3);
        Assert.Equal(TimeCode.FromSeconds(2), stack.Document.Clips.First(c => c.Id == c1Id).Length);
        Assert.Equal(TimeCode.FromSeconds(2), stack.Document.Clips.First(c => c.Id == c2Id).TrackStart);

        // Redo 0.05x then switch to 2.0x -> trims down to 1s, ripple pulls c2 back to 1s
        stack.Redo();
        stack.Execute(new SetClipSpeedCommand(c1Id, 2.0, Ripple: true));
        var fastClip = stack.Document.Clips.First(c => c.Id == c1Id);
        Assert.Equal(2.0, fastClip.EffectiveSpeed, 3);
        Assert.Equal(TimeCode.FromSeconds(1), fastClip.Length);
        Assert.Equal(TimeCode.FromSeconds(1), stack.Document.Clips.First(c => c.Id == c2Id).TrackStart);

        // Split retimed clip at 0.5s timeline -> both halves stay 2.0x and right SourceIn == 1.0s
        var rightSplitId = Guid.NewGuid();
        stack.Execute(new SplitClipCommand(c1Id, TimeCode.FromSeconds(0.5), rightSplitId));
        var leftHalf = stack.Document.Clips.First(c => c.Id == c1Id);
        var rightHalf = stack.Document.Clips.First(c => c.Id == rightSplitId);
        Assert.Equal(2.0, leftHalf.EffectiveSpeed, 3);
        Assert.Equal(2.0, rightHalf.EffectiveSpeed, 3);
        Assert.Equal(TimeCode.FromSeconds(1.0), rightHalf.SourceIn);

        // Detach audio from retimed clip preserves EffectiveSpeed
        var detachedId = Guid.NewGuid();
        stack.Execute(new DetachAudioCommand(rightSplitId, detachedId, a1.Id));
        var detached = stack.Document.Clips.First(c => c.Id == detachedId);
        Assert.Equal(2.0, detached.EffectiveSpeed, 3);

        // Extreme fast timelapse 50x on full 25s clip -> 0.5s output
        var tlId = Guid.NewGuid();
        stack.Execute(new AddClipCommand(new Clip(
            tlId, vAsset.Id, v1.Id,
            SourceIn: TimeCode.Zero,
            Length: TimeCode.FromSeconds(25),
            TrackStart: TimeCode.FromSeconds(60),
            Gain: 1.0, FadeIn: TimeCode.Zero, FadeOut: TimeCode.Zero, MuteSourceAudio: false)));
        stack.Execute(new SetClipSpeedCommand(tlId, 50.0, Ripple: false));
        var tlClip = stack.Document.Clips.First(c => c.Id == tlId);
        Assert.Equal(50.0, tlClip.EffectiveSpeed, 2);
        Assert.Equal(TimeCode.FromSeconds(0.5), tlClip.Length);

        // Serialization round-trip preserves Speed
        byte[] json = ProjectSerializer.SerializeToUtf8Bytes(stack.Document);
        var reloaded = ProjectSerializer.DeserializeFromUtf8Bytes(json);
        Assert.Equal(50.0, reloaded.Clips.First(c => c.Id == tlId).EffectiveSpeed, 2);
        Assert.Equal(2.0, reloaded.Clips.First(c => c.Id == c1Id).EffectiveSpeed, 3);
    }
}
