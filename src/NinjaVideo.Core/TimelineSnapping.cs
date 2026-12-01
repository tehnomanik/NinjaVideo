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
            var tailHandle = leftAsset.Duration - (left.SourceIn + left.Length);
            maxHalfFlicks = Math.Min(maxHalfFlicks, Math.Max(0, tailHandle.Flicks));
        }

        if (rightAsset is not null && rightAsset.Kind != MediaKind.Image)
        {
            var headHandle = right.SourceIn;
            maxHalfFlicks = Math.Min(maxHalfFlicks, Math.Max(0, headHandle.Flicks));
        }

        long maxFlicks = maxHalfFlicks == long.MaxValue
            ? minLen.Flicks
            : Math.Min(minLen.Flicks, maxHalfFlicks * 2);

        return Math.Max(0, new TimeCode(maxFlicks).TotalFrames(fps));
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
