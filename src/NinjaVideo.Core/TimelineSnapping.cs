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
