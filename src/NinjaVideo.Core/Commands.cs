using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace NinjaVideo.Core;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(AddAssetCommand), "add_asset")]
[JsonDerivedType(typeof(RemoveAssetCommand), "remove_asset")]
[JsonDerivedType(typeof(RelinkAssetCommand), "relink_asset")]
[JsonDerivedType(typeof(AddTrackCommand), "add_track")]
[JsonDerivedType(typeof(RemoveTrackCommand), "remove_track")]
[JsonDerivedType(typeof(SetTrackPropsCommand), "set_track_props")]
[JsonDerivedType(typeof(AddClipCommand), "add_clip")]
[JsonDerivedType(typeof(MoveClipCommand), "move_clip")]
[JsonDerivedType(typeof(TrimClipCommand), "trim_clip")]
[JsonDerivedType(typeof(SplitClipCommand), "split_clip")]
[JsonDerivedType(typeof(DeleteClipCommand), "delete_clip")]
[JsonDerivedType(typeof(DetachAudioCommand), "detach_audio")]
[JsonDerivedType(typeof(SetClipPropsCommand), "set_clip_props")]
[JsonDerivedType(typeof(SetClipTransformCommand), "set_clip_transform")]
[JsonDerivedType(typeof(SetClipSpeedCommand), "set_clip_speed")]
[JsonDerivedType(typeof(CloseGapCommand), "close_gap")]
[JsonDerivedType(typeof(AddTransitionCommand), "add_transition")]
[JsonDerivedType(typeof(SetTransitionCommand), "set_transition")]
[JsonDerivedType(typeof(RemoveTransitionCommand), "remove_transition")]
[JsonDerivedType(typeof(CompositeCommand), "composite")]
public interface ITimelineCommand
{
    string Title { get; }
    TimelineDocument Apply(TimelineDocument doc);
    TimelineDocument Revert(TimelineDocument doc);
    ITimelineCommand Bind(TimelineDocument doc) => this;
}

internal static class CommandHelpers
{
    public static ImmutableArray<Clip> SortClips(TimelineDocument doc, IEnumerable<Clip> clips)
    {
        var trackOrder = new Dictionary<Guid, int>(doc.Tracks.Length);
        for (int i = 0; i < doc.Tracks.Length; i++)
        {
            trackOrder[doc.Tracks[i].Id] = i;
        }

        return clips
            .OrderBy(c => trackOrder.TryGetValue(c.TrackId, out int idx) ? idx : int.MaxValue)
            .ThenBy(c => c.TrackStart)
            .ThenBy(c => c.Id)
            .ToImmutableArray();
    }

    public static TimeCode FindNextFreeSlot(
        IEnumerable<Clip> trackClips,
        TimeCode desiredStart,
        TimeCode length,
        Guid? ignoreClipId = null)
    {
        var start = TimeCode.Max(TimeCode.Zero, desiredStart);
        foreach (var c in trackClips.Where(c => c.Id != ignoreClipId).OrderBy(c => c.TrackStart))
        {
            if (start + length <= c.TrackStart)
            {
                break;
            }
            if (start < c.TrackEnd)
            {
                start = c.TrackEnd;
            }
        }
        return start;
    }

    public static ImmutableArray<Transition> PruneInvalidTransitions(TimelineDocument doc, ImmutableArray<Clip> nextClips)
    {
        var clipMap = nextClips.ToDictionary(c => c.Id);
        return doc.Transitions.Where(tr =>
        {
            if (!clipMap.TryGetValue(tr.LeftClipId, out var left) ||
                !clipMap.TryGetValue(tr.RightClipId, out var right))
            {
                return false;
            }
            return left.TrackId == tr.TrackId
                && right.TrackId == tr.TrackId
                && left.TrackEnd == right.TrackStart
                && tr.Duration <= TimeCode.Min(left.Length, right.Length);
        }).ToImmutableArray();
    }

    public static void ValidateTransitionHandles(
        TimelineDocument doc,
        Track track,
        Clip left,
        Clip right,
        TransitionType type,
        TimeCode duration)
    {
        var fps = doc.Settings.Fps;
        if (duration <= TimeCode.Zero)
            throw new InvalidOperationException("Transition duration must be positive.");
        if (left.TrackId != track.Id || right.TrackId != track.Id)
            throw new InvalidOperationException("Transition clips must belong to the same track.");
        if (left.TrackEnd != right.TrackStart)
            throw new InvalidOperationException("Transition requires two adjacent clips with no gap.");
        if (track.Kind == TrackKind.Audio && type != TransitionType.CrossFade)
            throw new InvalidOperationException("Audio tracks only support CrossFade transitions.");

        var minLen = TimeCode.Min(left.Length, right.Length);
        if (duration > minLen)
        {
            long maxFrames = minLen.TotalFrames(fps);
            throw new InvalidOperationException($"Transition duration exceeds adjacent clip length (max {maxFrames} frames).");
        }

        var half = duration / 2;
        var assets = doc.Assets.ToDictionary(a => a.Id);
        var leftAsset = assets[left.AssetId];
        var rightAsset = assets[right.AssetId];

        if (leftAsset.Kind != MediaKind.Image)
        {
            var tailHandle = left.GetTailTimelineHandle(leftAsset);
            if (half > tailHandle)
            {
                long missingFrames = (half - tailHandle).TotalFrames(fps);
                throw new InvalidOperationException($"Needs {Math.Max(1, missingFrames)} more frame(s) of media before the cut.");
            }
        }
        if (rightAsset.Kind != MediaKind.Image)
        {
            var headHandle = right.GetHeadTimelineHandle(rightAsset);
            if (half > headHandle)
            {
                long missingFrames = (half - headHandle).TotalFrames(fps);
                throw new InvalidOperationException($"Needs {Math.Max(1, missingFrames)} more frame(s) of media after the cut.");
            }
        }
    }
}

public sealed record AddAssetCommand(MediaAsset Asset) : ITimelineCommand
{
    [JsonIgnore] public string Title => $"Import {Path.GetFileName(Asset.OriginalPath)}";

    public TimelineDocument Apply(TimelineDocument doc)
    {
        if (doc.Assets.Any(a => a.Id == Asset.Id))
            throw new InvalidOperationException($"Asset {Asset.Id} already exists.");
        return doc with { Assets = doc.Assets.Add(Asset) };
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        return doc with { Assets = doc.Assets.RemoveAll(a => a.Id == Asset.Id) };
    }
}

public sealed record RemoveAssetCommand(Guid AssetId, [property: JsonIgnore] MediaAsset? RemovedAsset = null) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Remove asset";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var asset = doc.Assets.FirstOrDefault(a => a.Id == AssetId)
            ?? throw new InvalidOperationException($"Asset {AssetId} not found.");
        return this with { RemovedAsset = asset };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        if (doc.Clips.Any(c => c.AssetId == AssetId))
            throw new InvalidOperationException("Cannot remove an asset still used by timeline clips.");
        return doc with { Assets = doc.Assets.RemoveAll(a => a.Id == AssetId) };
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (RemovedAsset is null)
            throw new InvalidOperationException("RemoveAssetCommand must be bound before reverting.");
        return doc with { Assets = doc.Assets.Add(RemovedAsset) };
    }
}

public sealed record RelinkAssetCommand(
    Guid AssetId,
    string NewOriginalPath,
    string NewFingerprint,
    [property: JsonIgnore] string? PreviousOriginalPath = null,
    [property: JsonIgnore] string? PreviousFingerprint = null) : ITimelineCommand
{
    [JsonIgnore] public string Title => $"Relink {Path.GetFileName(NewOriginalPath)}";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var asset = doc.Assets.FirstOrDefault(a => a.Id == AssetId)
            ?? throw new InvalidOperationException($"Asset {AssetId} not found.");
        return this with
        {
            PreviousOriginalPath = asset.OriginalPath,
            PreviousFingerprint = asset.Fingerprint
        };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        int idx = -1;
        for (int i = 0; i < doc.Assets.Length; i++)
        {
            if (doc.Assets[i].Id == AssetId) { idx = i; break; }
        }
        if (idx < 0) throw new InvalidOperationException($"Asset {AssetId} not found.");

        var updated = doc.Assets[idx] with
        {
            OriginalPath = NewOriginalPath,
            Fingerprint = NewFingerprint
        };
        return doc with { Assets = doc.Assets.SetItem(idx, updated) };
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousOriginalPath is null || PreviousFingerprint is null)
            throw new InvalidOperationException("RelinkAssetCommand must be bound before reverting.");

        int idx = -1;
        for (int i = 0; i < doc.Assets.Length; i++)
        {
            if (doc.Assets[i].Id == AssetId) { idx = i; break; }
        }
        if (idx < 0) throw new InvalidOperationException($"Asset {AssetId} not found.");

        var reverted = doc.Assets[idx] with
        {
            OriginalPath = PreviousOriginalPath,
            Fingerprint = PreviousFingerprint
        };
        return doc with { Assets = doc.Assets.SetItem(idx, reverted) };
    }
}

public sealed record AddTrackCommand(Track Track) : ITimelineCommand
{
    [JsonIgnore] public string Title => $"Add track {Track.Name}";

    public TimelineDocument Apply(TimelineDocument doc)
    {
        if (doc.Tracks.Any(t => t.Id == Track.Id))
            throw new InvalidOperationException($"Track {Track.Id} already exists.");

        if (Track.Kind == TrackKind.Video)
        {
            int insertIdx = 0;
            for (int i = 0; i < doc.Tracks.Length; i++)
            {
                if (doc.Tracks[i].Kind == TrackKind.Video)
                    insertIdx = i + 1;
            }
            return doc with { Tracks = doc.Tracks.Insert(insertIdx, Track) };
        }

        return doc with { Tracks = doc.Tracks.Add(Track) };
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        return doc with { Tracks = doc.Tracks.RemoveAll(t => t.Id == Track.Id) };
    }
}

public sealed record RemoveTrackCommand(
    Guid TrackId,
    [property: JsonIgnore] Track? RemovedTrack = null,
    [property: JsonIgnore] int RemovedIndex = -1,
    [property: JsonIgnore] ImmutableArray<Clip> PreviousClips = default,
    [property: JsonIgnore] ImmutableArray<Transition> PreviousTransitions = default) : ITimelineCommand
{
    [JsonIgnore] public string Title => RemovedTrack is not null ? $"Remove track {RemovedTrack.Name}" : "Remove track";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        int idx = -1;
        for (int i = 0; i < doc.Tracks.Length; i++)
        {
            if (doc.Tracks[i].Id == TrackId) { idx = i; break; }
        }
        if (idx < 0)
            throw new InvalidOperationException($"Track {TrackId} not found.");

        return this with
        {
            RemovedTrack = doc.Tracks[idx],
            RemovedIndex = idx,
            PreviousClips = doc.Clips,
            PreviousTransitions = doc.Transitions
        };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var track = doc.Tracks.FirstOrDefault(t => t.Id == TrackId)
            ?? throw new InvalidOperationException($"Track {TrackId} not found.");

        if (doc.Tracks.Count(t => t.Kind == track.Kind) <= 1)
            throw new InvalidOperationException($"Cannot remove the last {track.Kind} track.");

        var nextTracks = doc.Tracks.RemoveAll(t => t.Id == TrackId);
        var nextClips = CommandHelpers.SortClips(doc with { Tracks = nextTracks }, doc.Clips.Where(c => c.TrackId != TrackId));
        var nextTransitions = CommandHelpers.PruneInvalidTransitions(doc, nextClips)
            .Where(tr => tr.TrackId != TrackId)
            .ToImmutableArray();

        var nextDoc = doc with { Tracks = nextTracks, Clips = nextClips, Transitions = nextTransitions };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (RemovedTrack is null || RemovedIndex < 0)
            throw new InvalidOperationException("RemoveTrackCommand must be bound before reverting.");

        int idx = Math.Clamp(RemovedIndex, 0, doc.Tracks.Length);
        var nextTracks = doc.Tracks.Insert(idx, RemovedTrack);
        return doc with
        {
            Tracks = nextTracks,
            Clips = PreviousClips,
            Transitions = PreviousTransitions
        };
    }
}

public sealed record SetTrackPropsCommand(
    Guid TrackId,
    double Gain,
    bool Muted,
    bool Locked,
    int HeightPx,
    [property: JsonIgnore] Track? PreviousTrack = null) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Edit track";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var prev = doc.Tracks.FirstOrDefault(t => t.Id == TrackId)
            ?? throw new InvalidOperationException($"Track {TrackId} not found.");
        return this with { PreviousTrack = prev };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        int idx = -1;
        for (int i = 0; i < doc.Tracks.Length; i++)
        {
            if (doc.Tracks[i].Id == TrackId) { idx = i; break; }
        }
        if (idx < 0) throw new InvalidOperationException($"Track {TrackId} not found.");

        var updated = doc.Tracks[idx] with
        {
            Gain = Math.Clamp(Gain, 0.0, 1.5),
            Muted = Muted,
            Locked = Locked,
            HeightPx = Math.Clamp(HeightPx, 32, 240)
        };
        return doc with { Tracks = doc.Tracks.SetItem(idx, updated) };
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousTrack is null)
            throw new InvalidOperationException("SetTrackPropsCommand must be bound before reverting.");
        int idx = doc.Tracks.IndexOf(doc.Tracks.First(t => t.Id == TrackId));
        return doc with { Tracks = doc.Tracks.SetItem(idx, PreviousTrack) };
    }
}

public sealed record AddClipCommand(Clip Clip) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Add clip";

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var fps = doc.Settings.Fps;
        var asset = doc.Assets.FirstOrDefault(a => a.Id == Clip.AssetId)
            ?? throw new InvalidOperationException($"Asset {Clip.AssetId} not found.");
        var track = doc.Tracks.FirstOrDefault(t => t.Id == Clip.TrackId)
            ?? throw new InvalidOperationException($"Track {Clip.TrackId} not found.");

        bool kindOk = asset.Kind switch
        {
            MediaKind.Video or MediaKind.Image => track.Kind == TrackKind.Video,
            MediaKind.Audio => track.Kind == TrackKind.Audio,
            _ => false
        };
        if (!kindOk)
            throw new InvalidOperationException($"Asset kind {asset.Kind} does not match track kind {track.Kind}.");

        var sourceIn = asset.Kind == MediaKind.Image
            ? TimeCode.Zero
            : TimeCode.Max(TimeCode.Zero, Clip.SourceIn.QuantizeToFrameGrid(fps));

        var speed = Clip.EffectiveSpeed;
        var length = TimeCode.Max(TimeCode.FromFrames(1, fps), Clip.Length.QuantizeToFrameGrid(fps));
        if (asset.Kind != MediaKind.Image &&
            sourceIn + TimeCode.FromFlicks((long)Math.Round(length.Flicks * speed)) > asset.Duration)
        {
            length = TimeCode.FromFlicks((long)Math.Floor((asset.Duration - sourceIn).Flicks / speed)).QuantizeFloor(fps);
            if (length <= TimeCode.Zero)
                throw new InvalidOperationException("Clip length does not fit within asset duration.");
        }

        var fadeIn = TimeCode.Clamp(Clip.FadeIn.QuantizeToFrameGrid(fps), TimeCode.Zero, length);
        var fadeOut = TimeCode.Clamp(Clip.FadeOut.QuantizeToFrameGrid(fps), TimeCode.Zero, length - fadeIn);

        var trackClips = doc.Clips.Where(c => c.TrackId == track.Id);
        var trackStart = CommandHelpers.FindNextFreeSlot(
            trackClips,
            Clip.TrackStart.QuantizeToFrameGrid(fps),
            length);

        var normalized = Clip with
        {
            SourceIn = sourceIn,
            Length = length,
            TrackStart = trackStart,
            Gain = Math.Clamp(Clip.Gain, 0.0, 4.0),
            FadeIn = fadeIn,
            FadeOut = fadeOut,
            Speed = speed
        };

        var nextClips = CommandHelpers.SortClips(doc, doc.Clips.Add(normalized));
        var nextDoc = doc with { Clips = nextClips };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        return doc with { Clips = doc.Clips.RemoveAll(c => c.Id == Clip.Id) };
    }
}

public sealed record MoveClipCommand(
    Guid ClipId,
    Guid TargetTrackId,
    TimeCode NewTrackStart,
    bool Ripple = false,
    [property: JsonIgnore] ImmutableArray<Clip> PreviousClips = default,
    [property: JsonIgnore] ImmutableArray<Transition> PreviousTransitions = default) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Move clip";

    public ITimelineCommand Bind(TimelineDocument doc) =>
        this with { PreviousClips = doc.Clips, PreviousTransitions = doc.Transitions };

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var fps = doc.Settings.Fps;
        var clip = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");
        var asset = doc.Assets.First(a => a.Id == clip.AssetId);
        var sourceTrack = doc.Tracks.FirstOrDefault(t => t.Id == clip.TrackId)
            ?? throw new InvalidOperationException($"Track {clip.TrackId} not found.");
        var targetTrack = doc.Tracks.FirstOrDefault(t => t.Id == TargetTrackId)
            ?? throw new InvalidOperationException($"Track {TargetTrackId} not found.");

        // Detached audio clips originate from a Video asset on an Audio track and move between Audio tracks.
        bool kindOk = asset.Kind switch
        {
            MediaKind.Audio => targetTrack.Kind == TrackKind.Audio,
            MediaKind.Image => targetTrack.Kind == TrackKind.Video,
            MediaKind.Video => sourceTrack.Kind == TrackKind.Audio
                ? targetTrack.Kind == TrackKind.Audio
                : targetTrack.Kind == TrackKind.Video,
            _ => false
        };
        if (!kindOk)
            throw new InvalidOperationException($"Cannot move {asset.Kind} clip to {targetTrack.Kind} track.");

        var desiredStart = TimeCode.Max(TimeCode.Zero, NewTrackStart.QuantizeToFrameGrid(fps));
        var delta = desiredStart - clip.TrackStart;

        IEnumerable<Clip> working = doc.Clips.Where(c => c.Id != ClipId);
        if (Ripple && TargetTrackId == clip.TrackId && delta != TimeCode.Zero)
        {
            // Shift all later clips on this track by delta, clamped so none go below zero or overlap earlier clips
            var earlierEnd = working
                .Where(c => c.TrackId == TargetTrackId && c.TrackStart < clip.TrackStart)
                .Select(c => c.TrackEnd)
                .DefaultIfEmpty(TimeCode.Zero)
                .Max();

            if (desiredStart < earlierEnd)
            {
                desiredStart = earlierEnd;
                delta = desiredStart - clip.TrackStart;
            }

            working = working.Select(c =>
            {
                if (c.TrackId == TargetTrackId && c.TrackStart >= clip.TrackEnd)
                {
                    return c with { TrackStart = TimeCode.Max(TimeCode.Zero, c.TrackStart + delta) };
                }
                return c;
            });
        }

        var finalStart = CommandHelpers.FindNextFreeSlot(
            working.Where(c => c.TrackId == TargetTrackId),
            desiredStart,
            clip.Length);

        var moved = clip with { TrackId = TargetTrackId, TrackStart = finalStart };
        var nextClips = CommandHelpers.SortClips(doc, working.Append(moved));
        var nextTransitions = CommandHelpers.PruneInvalidTransitions(doc, nextClips);
        var nextDoc = doc with { Clips = nextClips, Transitions = nextTransitions };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousClips.IsDefault)
            throw new InvalidOperationException("MoveClipCommand must be bound before reverting.");
        return doc with { Clips = PreviousClips, Transitions = PreviousTransitions };
    }
}

public sealed record TrimClipCommand(
    Guid ClipId,
    bool TrimLeftEdge,
    TimeCode Delta,
    bool Ripple = false,
    [property: JsonIgnore] ImmutableArray<Clip> PreviousClips = default,
    [property: JsonIgnore] ImmutableArray<Transition> PreviousTransitions = default) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Trim clip";

    public ITimelineCommand Bind(TimelineDocument doc) =>
        this with { PreviousClips = doc.Clips, PreviousTransitions = doc.Transitions };

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var fps = doc.Settings.Fps;
        var minLen = TimeCode.FromFrames(1, fps);
        var clip = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");
        var asset = doc.Assets.First(a => a.Id == clip.AssetId);
        var qDelta = Delta.QuantizeToFrameGrid(fps);

        var trackOthers = doc.Clips.Where(c => c.TrackId == clip.TrackId && c.Id != clip.Id).ToList();
        var prevNeighbor = trackOthers.Where(c => c.TrackEnd <= clip.TrackStart).OrderByDescending(c => c.TrackStart).FirstOrDefault();
        var nextNeighbor = trackOthers.Where(c => c.TrackStart >= clip.TrackEnd).OrderBy(c => c.TrackStart).FirstOrDefault();

        Clip trimmed;
        TimeCode rippleShift = TimeCode.Zero;

        if (TrimLeftEdge)
        {
            // qDelta > 0 trims inward (shortens left); qDelta < 0 trims outward (extends left)
            var minStart = prevNeighbor is not null ? prevNeighbor.TrackEnd : TimeCode.Zero;
            var maxStart = clip.TrackEnd - minLen;
            var newTrackStart = TimeCode.Clamp(clip.TrackStart + qDelta, minStart, maxStart);
            var actualDelta = newTrackStart - clip.TrackStart;

            if (asset.Kind != MediaKind.Image && actualDelta < TimeCode.Zero)
            {
                var maxOutward = clip.GetHeadTimelineHandle(asset).QuantizeFloor(fps);
                if (actualDelta < -maxOutward)
                {
                    actualDelta = -maxOutward;
                    newTrackStart = clip.TrackStart + actualDelta;
                }
            }

            var newLength = clip.Length - actualDelta;
            var srcDelta = TimeCode.FromFlicks((long)Math.Round(actualDelta.Flicks * clip.EffectiveSpeed));
            var newSourceInFinal = asset.Kind == MediaKind.Image
                ? TimeCode.Zero
                : TimeCode.Max(TimeCode.Zero, clip.SourceIn + srcDelta);

            var fadeIn = TimeCode.Min(clip.FadeIn, newLength);
            var fadeOut = TimeCode.Min(clip.FadeOut, newLength - fadeIn);

            trimmed = clip with
            {
                SourceIn = newSourceInFinal,
                Length = newLength,
                TrackStart = newTrackStart,
                FadeIn = fadeIn,
                FadeOut = fadeOut
            };

            if (Ripple)
            {
                // Keep TrackStart fixed at old start, shift everything right by -actualDelta
                trimmed = trimmed with { TrackStart = clip.TrackStart };
                rippleShift = newLength - clip.Length;
            }
        }
        else
        {
            // Trim right edge: qDelta > 0 extends right, qDelta < 0 shortens right
            var newLength = clip.Length + qDelta;
            if (newLength < minLen) newLength = minLen;

            if (asset.Kind != MediaKind.Image)
            {
                var maxLen = TimeCode.FromFlicks((long)Math.Floor((asset.Duration - clip.SourceIn).Flicks / clip.EffectiveSpeed)).QuantizeFloor(fps);
                if (newLength > maxLen)
                    newLength = maxLen;
            }
            if (!Ripple && nextNeighbor is not null && clip.TrackStart + newLength > nextNeighbor.TrackStart)
            {
                newLength = nextNeighbor.TrackStart - clip.TrackStart;
            }
            if (newLength < minLen) newLength = minLen;

            var fadeIn = TimeCode.Min(clip.FadeIn, newLength);
            var fadeOut = TimeCode.Min(clip.FadeOut, newLength - fadeIn);

            trimmed = clip with
            {
                Length = newLength,
                FadeIn = fadeIn,
                FadeOut = fadeOut
            };

            if (Ripple)
            {
                rippleShift = newLength - clip.Length;
            }
        }

        var nextClipsList = doc.Clips.Select(c =>
        {
            if (c.Id == clip.Id) return trimmed;
            if (Ripple && rippleShift != TimeCode.Zero && c.TrackId == clip.TrackId && c.TrackStart >= clip.TrackEnd)
            {
                return c with { TrackStart = TimeCode.Max(TimeCode.Zero, c.TrackStart + rippleShift) };
            }
            return c;
        });

        var nextClips = CommandHelpers.SortClips(doc, nextClipsList);
        var nextTransitions = CommandHelpers.PruneInvalidTransitions(doc, nextClips);
        var nextDoc = doc with { Clips = nextClips, Transitions = nextTransitions };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousClips.IsDefault)
            throw new InvalidOperationException("TrimClipCommand must be bound before reverting.");
        return doc with { Clips = PreviousClips, Transitions = PreviousTransitions };
    }
}

public sealed record SplitClipCommand(
    Guid ClipId,
    TimeCode SplitTime,
    Guid NewRightClipId,
    [property: JsonIgnore] Clip? OriginalClip = null,
    [property: JsonIgnore] ImmutableArray<Transition> PreviousTransitions = default) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Split clip";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var orig = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");
        return this with { OriginalClip = orig, PreviousTransitions = doc.Transitions };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var fps = doc.Settings.Fps;
        var clip = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");
        var asset = doc.Assets.First(a => a.Id == clip.AssetId);

        var t = SplitTime.QuantizeToFrameGrid(fps);
        if (t <= clip.TrackStart || t >= clip.TrackEnd)
            throw new InvalidOperationException("Split time must fall strictly inside the clip bounds.");

        var leftLen = t - clip.TrackStart;
        var rightLen = clip.Length - leftLen;

        var leftFadeIn = TimeCode.Min(clip.FadeIn, leftLen);
        var leftFadeOut = TimeCode.Min(clip.FadeOut, leftLen - leftFadeIn);

        var rightFadeIn = TimeCode.Min(clip.FadeIn, rightLen);
        var rightFadeOut = TimeCode.Min(clip.FadeOut, rightLen - rightFadeIn);

        var leftClip = clip with
        {
            Length = leftLen,
            FadeIn = leftFadeIn,
            FadeOut = leftFadeOut
        };

        var rightClip = clip with
        {
            Id = NewRightClipId,
            TrackStart = t,
            SourceIn = asset.Kind == MediaKind.Image
                ? TimeCode.Zero
                : TimeCode.Min(asset.Duration, clip.SourceIn + TimeCode.FromFlicks((long)Math.Round(leftLen.Flicks * clip.EffectiveSpeed))),
            Length = rightLen,
            FadeIn = rightFadeIn,
            FadeOut = rightFadeOut
        };

        var nextClips = CommandHelpers.SortClips(
            doc,
            doc.Clips.Where(c => c.Id != ClipId).Append(leftClip).Append(rightClip));

        var nextTransitionsBuilder = ImmutableArray.CreateBuilder<Transition>(doc.Transitions.Length);
        foreach (var tr in doc.Transitions)
        {
            var half = tr.Duration / 2;
            if (tr.LeftClipId == ClipId)
            {
                // Transition sits at clip's trailing cut; keep & repoint to rightClip unless razor cut inside [C - D/2, C) or shorter than Duration
                if (t <= clip.TrackEnd - half && tr.Duration <= rightClip.Length)
                    nextTransitionsBuilder.Add(tr with { LeftClipId = NewRightClipId });
            }
            else if (tr.RightClipId == ClipId)
            {
                // Transition sits at clip's leading cut; keep on leftClip (ClipId) unless razor cut inside [C, C + D/2) or shorter than Duration
                if (t >= clip.TrackStart + half && tr.Duration <= leftClip.Length)
                    nextTransitionsBuilder.Add(tr);
            }
            else
            {
                nextTransitionsBuilder.Add(tr);
            }
        }
        var nextTransitions = CommandHelpers.PruneInvalidTransitions(
            doc with { Transitions = nextTransitionsBuilder.ToImmutable() },
            nextClips);

        var nextDoc = doc with { Clips = nextClips, Transitions = nextTransitions };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (OriginalClip is null || PreviousTransitions.IsDefault)
            throw new InvalidOperationException("SplitClipCommand must be bound before reverting.");
        var nextClips = CommandHelpers.SortClips(
            doc,
            doc.Clips.Where(c => c.Id != ClipId && c.Id != NewRightClipId).Append(OriginalClip));
        return doc with { Clips = nextClips, Transitions = PreviousTransitions };
    }
}

public sealed record DeleteClipCommand(
    Guid ClipId,
    bool Ripple = false,
    [property: JsonIgnore] ImmutableArray<Clip> PreviousClips = default,
    [property: JsonIgnore] ImmutableArray<Transition> PreviousTransitions = default) : ITimelineCommand
{
    [JsonIgnore] public string Title => Ripple ? "Ripple delete clip" : "Delete clip";

    public ITimelineCommand Bind(TimelineDocument doc) =>
        this with { PreviousClips = doc.Clips, PreviousTransitions = doc.Transitions };

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var clip = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");

        IEnumerable<Clip> remaining = doc.Clips.Where(c => c.Id != ClipId);
        if (Ripple)
        {
            remaining = remaining.Select(c =>
            {
                if (c.TrackId == clip.TrackId && c.TrackStart >= clip.TrackEnd)
                {
                    return c with { TrackStart = TimeCode.Max(TimeCode.Zero, c.TrackStart - clip.Length) };
                }
                return c;
            });
        }

        var nextClips = CommandHelpers.SortClips(doc, remaining);
        var nextTransitions = CommandHelpers.PruneInvalidTransitions(doc, nextClips);
        var nextDoc = doc with { Clips = nextClips, Transitions = nextTransitions };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousClips.IsDefault)
            throw new InvalidOperationException("DeleteClipCommand must be bound before reverting.");
        return doc with { Clips = PreviousClips, Transitions = PreviousTransitions };
    }
}

public sealed record DetachAudioCommand(
    Guid VideoClipId,
    Guid NewAudioClipId,
    Guid TargetAudioTrackId,
    [property: JsonIgnore] Clip? PreviousVideoClip = null) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Detach audio";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var prev = doc.Clips.FirstOrDefault(c => c.Id == VideoClipId)
            ?? throw new InvalidOperationException($"Clip {VideoClipId} not found.");
        return this with { PreviousVideoClip = prev };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var vClip = doc.Clips.FirstOrDefault(c => c.Id == VideoClipId)
            ?? throw new InvalidOperationException($"Clip {VideoClipId} not found.");
        var asset = doc.Assets.First(a => a.Id == vClip.AssetId);
        if (asset.Kind != MediaKind.Video)
            throw new InvalidOperationException("Only video clips can detach audio.");

        var audioTrack = doc.Tracks.FirstOrDefault(t => t.Id == TargetAudioTrackId && t.Kind == TrackKind.Audio)
            ?? throw new InvalidOperationException($"Audio track {TargetAudioTrackId} not found.");

        var mutedVideo = vClip with { MuteSourceAudio = true };
        var audioStart = CommandHelpers.FindNextFreeSlot(
            doc.Clips.Where(c => c.TrackId == audioTrack.Id),
            vClip.TrackStart,
            vClip.Length);

        // Detached audio clips live on an Audio track while referencing the parent Video asset's audio stream (permitted by invariant 6).
        var detachedAudio = new Clip(
            Id: NewAudioClipId,
            AssetId: vClip.AssetId,
            TrackId: audioTrack.Id,
            SourceIn: vClip.SourceIn,
            Length: vClip.Length,
            TrackStart: audioStart,
            Gain: vClip.Gain,
            FadeIn: vClip.FadeIn,
            FadeOut: vClip.FadeOut,
            MuteSourceAudio: false,
            Speed: vClip.EffectiveSpeed);

        var nextClips = CommandHelpers.SortClips(
            doc,
            doc.Clips.Where(c => c.Id != VideoClipId).Append(mutedVideo).Append(detachedAudio));
        var nextDoc = doc with { Clips = nextClips };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousVideoClip is null)
            throw new InvalidOperationException("DetachAudioCommand must be bound before reverting.");
        var nextClips = CommandHelpers.SortClips(
            doc,
            doc.Clips.Where(c => c.Id != VideoClipId && c.Id != NewAudioClipId).Append(PreviousVideoClip));
        return doc with { Clips = nextClips };
    }
}

public sealed record SetClipPropsCommand(
    Guid ClipId,
    double Gain,
    TimeCode FadeIn,
    TimeCode FadeOut,
    bool MuteSourceAudio,
    [property: JsonIgnore] Clip? PreviousClip = null) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Edit clip properties";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var prev = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");
        return this with { PreviousClip = prev };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var fps = doc.Settings.Fps;
        var clip = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");

        var fadeIn = TimeCode.Clamp(FadeIn.QuantizeToFrameGrid(fps), TimeCode.Zero, clip.Length);
        var fadeOut = TimeCode.Clamp(FadeOut.QuantizeToFrameGrid(fps), TimeCode.Zero, clip.Length - fadeIn);

        var updated = clip with
        {
            Gain = Math.Clamp(Gain, 0.0, 4.0),
            FadeIn = fadeIn,
            FadeOut = fadeOut,
            MuteSourceAudio = MuteSourceAudio
        };

        var nextClips = CommandHelpers.SortClips(doc, doc.Clips.Where(c => c.Id != ClipId).Append(updated));
        var nextDoc = doc with { Clips = nextClips };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousClip is null)
            throw new InvalidOperationException("SetClipPropsCommand must be bound before reverting.");
        var nextClips = CommandHelpers.SortClips(doc, doc.Clips.Where(c => c.Id != ClipId).Append(PreviousClip));
        return doc with { Clips = nextClips };
    }
}

public sealed record SetClipTransformCommand(
    Guid ClipId,
    double Scale,
    double OffsetX,
    double OffsetY,
    double RotationDegrees,
    double Opacity,
    bool FillFrame,
    [property: JsonIgnore] Clip? PreviousClip = null) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Adjust clip transform";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var prev = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");
        return this with { PreviousClip = prev };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var clip = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");

        var updated = clip with
        {
            Scale = ClampFinite(Scale, 0.05, 8.0, 1.0),
            OffsetX = ClampFinite(OffsetX, -8000.0, 8000.0, 0.0),
            OffsetY = ClampFinite(OffsetY, -8000.0, 8000.0, 0.0),
            RotationDegrees = ClampFinite(RotationDegrees, -360.0, 360.0, 0.0),
            Opacity = ClampFinite(Opacity, 0.0, 1.0, 1.0),
            FillFrame = FillFrame
        };

        var nextClips = CommandHelpers.SortClips(doc, doc.Clips.Where(c => c.Id != ClipId).Append(updated));
        var nextDoc = doc with { Clips = nextClips };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousClip is null)
            throw new InvalidOperationException("SetClipTransformCommand must be bound before reverting.");
        var nextClips = CommandHelpers.SortClips(doc, doc.Clips.Where(c => c.Id != ClipId).Append(PreviousClip));
        return doc with { Clips = nextClips };
    }

    private static double ClampFinite(double v, double min, double max, double fallback) =>
        double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;
}

public sealed record SetClipSpeedCommand(
    Guid ClipId,
    double Speed,
    bool Ripple = false,
    [property: JsonIgnore] ImmutableArray<Clip> PreviousClips = default,
    [property: JsonIgnore] ImmutableArray<Transition> PreviousTransitions = default) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Change clip speed";

    public ITimelineCommand Bind(TimelineDocument doc) =>
        this with { PreviousClips = doc.Clips, PreviousTransitions = doc.Transitions };

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var fps = doc.Settings.Fps;
        var minLen = TimeCode.FromFrames(1, fps);
        var clip = doc.Clips.FirstOrDefault(c => c.Id == ClipId)
            ?? throw new InvalidOperationException($"Clip {ClipId} not found.");
        var asset = doc.Assets.First(a => a.Id == clip.AssetId);

        double targetSpeed = double.IsFinite(Speed) ? Math.Clamp(Speed, Clip.MinSpeed, Clip.MaxSpeed) : 1.0;

        TimeCode newLength = clip.Length;
        if (asset.Kind != MediaKind.Image)
        {
            var srcSpan = clip.SourceSpan;
            if (srcSpan <= TimeCode.Zero) srcSpan = minLen;

            var idealLen = TimeCode.FromFlicks((long)Math.Floor(srcSpan.Flicks / targetSpeed)).QuantizeFloor(fps);
            newLength = TimeCode.Max(minLen, idealLen);

            var availSrc = TimeCode.Max(TimeCode.Zero, asset.Duration - clip.SourceIn);
            if (TimeCode.FromFlicks((long)Math.Round(newLength.Flicks * targetSpeed)) > availSrc)
            {
                double maxAllowedSpeed = Math.Max(Clip.MinSpeed, availSrc.Flicks / (double)Math.Max(1L, newLength.Flicks));
                targetSpeed = Math.Min(targetSpeed, maxAllowedSpeed);
            }
        }

        var fadeIn = TimeCode.Min(clip.FadeIn, newLength);
        var fadeOut = TimeCode.Min(clip.FadeOut, newLength - fadeIn);

        var updated = clip with
        {
            Speed = targetSpeed,
            Length = newLength,
            FadeIn = fadeIn,
            FadeOut = fadeOut
        };

        var deltaLen = newLength - clip.Length;
        var nextNeighbor = doc.Clips
            .Where(c => c.TrackId == clip.TrackId && c.Id != clip.Id && c.TrackStart >= clip.TrackEnd)
            .OrderBy(c => c.TrackStart)
            .FirstOrDefault();

        TimeCode downstreamShift = TimeCode.Zero;
        if (Ripple)
        {
            downstreamShift = deltaLen;
        }
        else if (deltaLen > TimeCode.Zero && nextNeighbor is not null)
        {
            var overlap = (clip.TrackStart + newLength) - nextNeighbor.TrackStart;
            if (overlap > TimeCode.Zero)
                downstreamShift = overlap;
        }

        var nextClipsList = doc.Clips.Select(c =>
        {
            if (c.Id == clip.Id) return updated;
            if (downstreamShift != TimeCode.Zero && c.TrackId == clip.TrackId && c.TrackStart >= clip.TrackEnd)
                return c with { TrackStart = TimeCode.Max(TimeCode.Zero, c.TrackStart + downstreamShift) };
            return c;
        });

        var nextClips = CommandHelpers.SortClips(doc, nextClipsList);
        var nextTransitions = CommandHelpers.PruneInvalidTransitions(doc, nextClips);
        var nextDoc = doc with { Clips = nextClips, Transitions = nextTransitions };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousClips.IsDefault)
            throw new InvalidOperationException("SetClipSpeedCommand must be bound before reverting.");
        return doc with { Clips = PreviousClips, Transitions = PreviousTransitions };
    }
}

public sealed record AddTransitionCommand(Transition Transition) : ITimelineCommand
{
    [JsonIgnore] public string Title => $"Add {Transition.Type} transition";

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var track = doc.Tracks.FirstOrDefault(t => t.Id == Transition.TrackId)
            ?? throw new InvalidOperationException($"Track {Transition.TrackId} not found.");
        var left = doc.Clips.FirstOrDefault(c => c.Id == Transition.LeftClipId)
            ?? throw new InvalidOperationException($"Left clip {Transition.LeftClipId} not found.");
        var right = doc.Clips.FirstOrDefault(c => c.Id == Transition.RightClipId)
            ?? throw new InvalidOperationException($"Right clip {Transition.RightClipId} not found.");

        if (doc.Transitions.Any(t => t.LeftClipId == Transition.LeftClipId && t.RightClipId == Transition.RightClipId))
            throw new InvalidOperationException("A transition already exists on this cut.");

        var qDur = Transition.Duration.QuantizeToFrameGrid(doc.Settings.Fps);
        CommandHelpers.ValidateTransitionHandles(doc, track, left, right, Transition.Type, qDur);

        var normalized = Transition with { Duration = qDur };
        var nextDoc = doc with { Transitions = doc.Transitions.Add(normalized) };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        return doc with { Transitions = doc.Transitions.RemoveAll(t => t.Id == Transition.Id) };
    }
}

public sealed record SetTransitionCommand(
    Guid TransitionId,
    TransitionType Type,
    TimeCode Duration,
    TransitionEasing Easing = TransitionEasing.Linear,
    [property: JsonIgnore] Transition? PreviousTransition = null) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Edit transition";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var prev = doc.Transitions.FirstOrDefault(t => t.Id == TransitionId)
            ?? throw new InvalidOperationException($"Transition {TransitionId} not found.");
        return this with { PreviousTransition = prev };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        int idx = -1;
        for (int i = 0; i < doc.Transitions.Length; i++)
        {
            if (doc.Transitions[i].Id == TransitionId) { idx = i; break; }
        }
        if (idx < 0) throw new InvalidOperationException($"Transition {TransitionId} not found.");

        var existing = doc.Transitions[idx];
        var track = doc.Tracks.First(t => t.Id == existing.TrackId);
        var left = doc.Clips.First(c => c.Id == existing.LeftClipId);
        var right = doc.Clips.First(c => c.Id == existing.RightClipId);

        var qDur = Duration.QuantizeToFrameGrid(doc.Settings.Fps);
        CommandHelpers.ValidateTransitionHandles(doc, track, left, right, Type, qDur);

        var updated = existing with { Type = Type, Duration = qDur, Easing = Easing };
        var nextDoc = doc with { Transitions = doc.Transitions.SetItem(idx, updated) };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousTransition is null)
            throw new InvalidOperationException("SetTransitionCommand must be bound before reverting.");
        int idx = doc.Transitions.IndexOf(doc.Transitions.First(t => t.Id == TransitionId));
        return doc with { Transitions = doc.Transitions.SetItem(idx, PreviousTransition) };
    }
}

public sealed record CloseGapCommand(
    Guid TrackId,
    TimeCode GapStart,
    TimeCode GapEnd,
    [property: JsonIgnore] ImmutableArray<Clip> PreviousClips = default,
    [property: JsonIgnore] ImmutableArray<Transition> PreviousTransitions = default) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Close empty gap";

    public ITimelineCommand Bind(TimelineDocument doc) =>
        this with { PreviousClips = doc.Clips, PreviousTransitions = doc.Transitions };

    public TimelineDocument Apply(TimelineDocument doc)
    {
        if (doc.Tracks.All(t => t.Id != TrackId))
            throw new InvalidOperationException($"Track {TrackId} not found.");
        if (GapEnd <= GapStart)
            throw new InvalidOperationException("Gap end must be strictly after gap start.");

        var delta = GapEnd - GapStart;
        var nextClips = CommandHelpers.SortClips(doc, doc.Clips.Select(c =>
        {
            if (c.TrackId == TrackId && c.TrackStart >= GapEnd)
            {
                return c with { TrackStart = TimeCode.Max(TimeCode.Zero, c.TrackStart - delta) };
            }
            return c;
        }));

        var nextTransitions = CommandHelpers.PruneInvalidTransitions(doc, nextClips);
        var nextDoc = doc with { Clips = nextClips, Transitions = nextTransitions };
        TimelineInvariants.EnsureValid(nextDoc);
        return nextDoc;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (PreviousClips.IsDefault)
            throw new InvalidOperationException("CloseGapCommand must be bound before reverting.");
        return doc with { Clips = PreviousClips, Transitions = PreviousTransitions };
    }
}

public sealed record RemoveTransitionCommand(
    Guid TransitionId,
    [property: JsonIgnore] Transition? RemovedTransition = null) : ITimelineCommand
{
    [JsonIgnore] public string Title => "Remove transition";

    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var prev = doc.Transitions.FirstOrDefault(t => t.Id == TransitionId)
            ?? throw new InvalidOperationException($"Transition {TransitionId} not found.");
        return this with { RemovedTransition = prev };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        return doc with { Transitions = doc.Transitions.RemoveAll(t => t.Id == TransitionId) };
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        if (RemovedTransition is null)
            throw new InvalidOperationException("RemoveTransitionCommand must be bound before reverting.");
        return doc with { Transitions = doc.Transitions.Add(RemovedTransition) };
    }
}

public sealed record CompositeCommand(
    string Title,
    ImmutableArray<ITimelineCommand> Commands) : ITimelineCommand
{
    public ITimelineCommand Bind(TimelineDocument doc)
    {
        var bound = ImmutableArray.CreateBuilder<ITimelineCommand>(Commands.Length);
        var current = doc;
        foreach (var cmd in Commands)
        {
            var b = cmd.Bind(current);
            bound.Add(b);
            current = b.Apply(current);
        }
        return this with { Commands = bound.MoveToImmutable() };
    }

    public TimelineDocument Apply(TimelineDocument doc)
    {
        var current = doc;
        foreach (var cmd in Commands)
        {
            current = cmd.Apply(current);
        }
        return current;
    }

    public TimelineDocument Revert(TimelineDocument doc)
    {
        var current = doc;
        for (int i = Commands.Length - 1; i >= 0; i--)
        {
            current = Commands[i].Revert(current);
        }
        return current;
    }
}
