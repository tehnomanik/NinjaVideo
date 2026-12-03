using System.Collections.Immutable;

namespace NinjaVideo.Core;

public static class TimelineSnapping
{
    public readonly record struct SnapResult(TimeCode SnappedTime, bool DidSnap, TimeCode? MatchedCandidate);

    /// <summary>
    /// Snaps <paramref name="target"/> to the nearest candidate within <paramref name="threshold"/>.
    /// </summary>
    public static SnapResult Snap(TimeCode target, IEnumerable<TimeCode> candidates, TimeCode threshold)
    {
        if (threshold < TimeCode.Zero)
            throw new ArgumentOutOfRangeException(nameof(threshold), "Threshold must be non-negative.");

        TimeCode? best = null;
        long bestDist = long.MaxValue;

        foreach (var c in candidates)
        {
            long dist = Math.Abs(c.Flicks - target.Flicks);
            if (dist <= threshold.Flicks && dist < bestDist)
            {
                bestDist = dist;
                best = c;
            }
        }

        return best.HasValue
            ? new SnapResult(best.Value, true, best.Value)
            : new SnapResult(target, false, null);
    }
}

public static class TransitionHandles
{
    /// <summary>
    /// Computes the maximum valid symmetric transition duration (in project frames) allowed by
    /// clip lengths and left tail / right head media handles.
    /// </summary>
    public static long ComputeMaxFrames(TimelineDocument doc, Clip left, Clip right)
    {
        var fps = doc.Settings.Fps;
        var minLen = TimeCode.Min(left.Length, right.Length);
        long maxHalfFlicks = long.MaxValue;

        var leftAsset = doc.Assets.FirstOrDefault(a => a.Id == left.AssetId);
        var rightAsset = doc.Assets.FirstOrDefault(a => a.Id == right.AssetId);

        if (leftAsset is not null && leftAsset.Kind != MediaKind.Image)
        {
            var tailHandle = left.GetTailTimelineHandle(leftAsset);
            maxHalfFlicks = Math.Min(maxHalfFlicks, Math.Max(0, tailHandle.Flicks));
        }

        if (rightAsset is not null && rightAsset.Kind != MediaKind.Image)
        {
            var headHandle = right.GetHeadTimelineHandle(rightAsset);
            maxHalfFlicks = Math.Min(maxHalfFlicks, Math.Max(0, headHandle.Flicks));
        }

        long maxFlicks = maxHalfFlicks == long.MaxValue
            ? minLen.Flicks
            : Math.Min(minLen.Flicks, maxHalfFlicks * 2);

        return Math.Max(0, new TimeCode(maxFlicks).TotalFrames(fps));
    }

    /// <summary>
    /// Computes the maximum transition duration (in project frames) achievable when missing
    /// handles are created automatically by trimming adjacent untrimmed clips inward.
    /// </summary>
    public static long ComputeMaxAutoHandleFrames(TimelineDocument doc, Clip left, Clip right)
    {
        var fps = doc.Settings.Fps;
        var leftAsset = doc.Assets.FirstOrDefault(a => a.Id == left.AssetId);
        var rightAsset = doc.Assets.FirstOrDefault(a => a.Id == right.AssetId);

        long leftLenFrames = left.Length.TotalFrames(fps);
        long rightLenFrames = right.Length.TotalFrames(fps);

        long leftMax = leftLenFrames;
        if (leftAsset is not null && leftAsset.Kind != MediaKind.Image)
        {
            long tailFrames = Math.Max(0, left.GetTailTimelineHandle(leftAsset).TotalFrames(fps));
            long totalFrames = leftLenFrames + tailFrames;
            long prevFrames = doc.Transitions.FirstOrDefault(t => t.RightClipId == left.Id)?.Duration.TotalFrames(fps) ?? 0;
            long maxExpandable = (2 * totalFrames) / 3;
            if (prevFrames > 0)
                maxExpandable = Math.Min(maxExpandable, 2 * Math.Max(0, totalFrames - prevFrames));
            leftMax = Math.Max(Math.Min(leftLenFrames, tailFrames * 2), Math.Min(leftLenFrames, maxExpandable));
        }

        long rightMax = rightLenFrames;
        if (rightAsset is not null && rightAsset.Kind != MediaKind.Image)
        {
            long headFrames = Math.Max(0, right.GetHeadTimelineHandle(rightAsset).TotalFrames(fps));
            long totalFrames = rightLenFrames + headFrames;
            long nextFrames = doc.Transitions.FirstOrDefault(t => t.LeftClipId == right.Id)?.Duration.TotalFrames(fps) ?? 0;
            long maxExpandable = (2 * totalFrames) / 3;
            if (nextFrames > 0)
                maxExpandable = Math.Min(maxExpandable, 2 * Math.Max(0, totalFrames - nextFrames));
            rightMax = Math.Max(Math.Min(rightLenFrames, headFrames * 2), Math.Min(rightLenFrames, maxExpandable));
        }

        return Math.Max(0, Math.Min(leftMax, rightMax));
    }

    /// <summary>
    /// Builds an <see cref="AddTransitionCommand"/> or wraps minimal ripple trims +
    /// <see cref="AddTransitionCommand"/> in a <see cref="CompositeCommand"/> when handles are short.
    /// </summary>
    public static ITimelineCommand BuildAddTransitionWithAutoHandles(
        TimelineDocument doc,
        Track track,
        Clip left,
        Clip right,
        Transition transition) =>
        BuildTransitionWithAutoHandlesCore(
            doc, track, left, right,
            transition.Type, transition.Duration,
            new AddTransitionCommand(transition),
            $"Add {transition.Type} transition");

    /// <summary>
    /// Builds a <see cref="SetTransitionCommand"/> or wraps minimal ripple trims +
    /// <see cref="SetTransitionCommand"/> in a <see cref="CompositeCommand"/> when expanding
    /// a transition beyond existing handles.
    /// </summary>
    public static ITimelineCommand BuildSetTransitionWithAutoHandles(
        TimelineDocument doc,
        Track track,
        Clip left,
        Clip right,
        Guid transitionId,
        TransitionType type,
        TimeCode duration,
        TransitionEasing easing) =>
        BuildTransitionWithAutoHandlesCore(
            doc, track, left, right,
            type, duration,
            new SetTransitionCommand(transitionId, type, duration, easing),
            "Resize transition");

    private static ITimelineCommand BuildTransitionWithAutoHandlesCore(
        TimelineDocument doc,
        Track track,
        Clip left,
        Clip right,
        TransitionType type,
        TimeCode duration,
        ITimelineCommand innerCommand,
        string compositeTitle)
    {
        var fps = doc.Settings.Fps;
        var qDur = duration.QuantizeToFrameGrid(fps);
        if (qDur <= TimeCode.Zero
            || left.TrackId != track.Id
            || right.TrackId != track.Id
            || left.TrackEnd != right.TrackStart
            || (track.Kind == TrackKind.Audio && type != TransitionType.CrossFade))
        {
            return innerCommand;
        }

        var leftAsset = doc.Assets.FirstOrDefault(a => a.Id == left.AssetId);
        var rightAsset = doc.Assets.FirstOrDefault(a => a.Id == right.AssetId);
        if (leftAsset is null || rightAsset is null)
            return innerCommand;

        var oneFrame = TimeCode.FromFrames(1, fps);
        long frameFlicks = Math.Max(1L, oneFrame.Flicks);
        var half = qDur / 2;

        long tailTrimFrames = 0;
        if (leftAsset.Kind != MediaKind.Image)
        {
            var tailHandle = TimeCode.Max(TimeCode.Zero, left.GetTailTimelineHandle(leftAsset));
            if (tailHandle < half)
                tailTrimFrames = (half.Flicks - tailHandle.Flicks + frameFlicks - 1) / frameFlicks;
        }

        long headTrimFrames = 0;
        if (rightAsset.Kind != MediaKind.Image)
        {
            var headHandle = TimeCode.Max(TimeCode.Zero, right.GetHeadTimelineHandle(rightAsset));
            if (headHandle < half)
                headTrimFrames = (half.Flicks - headHandle.Flicks + frameFlicks - 1) / frameFlicks;
        }

        if (tailTrimFrames == 0 && headTrimFrames == 0)
            return innerCommand;

        var tailTrim = tailTrimFrames > 0 ? TimeCode.FromFrames(tailTrimFrames, fps) : TimeCode.Zero;
        var headTrim = headTrimFrames > 0 ? TimeCode.FromFrames(headTrimFrames, fps) : TimeCode.Zero;

        var prevLeftTr = doc.Transitions.FirstOrDefault(t => t.RightClipId == left.Id);
        var nextRightTr = doc.Transitions.FirstOrDefault(t => t.LeftClipId == right.Id);
        var minLeftKeep = TimeCode.Max(oneFrame, prevLeftTr is not null ? TimeCode.Max(qDur, prevLeftTr.Duration) : qDur);
        var minRightKeep = TimeCode.Max(oneFrame, nextRightTr is not null ? TimeCode.Max(qDur, nextRightTr.Duration) : qDur);

        if (left.Length - tailTrim < minLeftKeep || right.Length - headTrim < minRightKeep)
            return innerCommand;

        var cmds = ImmutableArray.CreateBuilder<ITimelineCommand>(3);
        if (tailTrim > TimeCode.Zero)
            cmds.Add(new TrimClipCommand(left.Id, TrimLeftEdge: false, Delta: -tailTrim, Ripple: true));
        if (headTrim > TimeCode.Zero)
            cmds.Add(new TrimClipCommand(right.Id, TrimLeftEdge: true, Delta: headTrim, Ripple: true));
        cmds.Add(innerCommand);

        return new CompositeCommand(compositeTitle, cmds.ToImmutable());
    }
}

public static class TimelineGapHelper
{
    /// <summary>
    /// If <paramref name="time"/> falls inside an empty gap on <paramref name="trackId"/> with downstream
    /// clips after it, returns [GapStart, GapEnd). Returns null if no downstream clip follows.
    /// </summary>
    public static (TimeCode GapStart, TimeCode GapEnd)? FindEmptyGapAt(TimelineDocument doc, Guid trackId, TimeCode time)
    {
        var trackClips = doc.Clips
            .Where(c => c.TrackId == trackId)
            .OrderBy(c => c.TrackStart)
            .ToList();

        if (trackClips.Count == 0)
            return null;

        TimeCode cursor = TimeCode.Zero;
        foreach (var c in trackClips)
        {
            if (time >= cursor && time < c.TrackStart && c.TrackStart > cursor)
                return (cursor, c.TrackStart);

            if (time >= c.TrackStart && time < c.TrackEnd)
                return null; // Inside a clip, not a gap

            cursor = c.TrackEnd;
        }

        return null;
    }
}
