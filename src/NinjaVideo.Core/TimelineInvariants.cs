namespace NinjaVideo.Core;

public static class TimelineInvariants
{
    public static IReadOnlyList<string> Validate(TimelineDocument doc)
    {
        var errors = new List<string>();
        var assets = doc.Assets.ToDictionary(a => a.Id);
        var tracks = doc.Tracks.ToDictionary(t => t.Id);
        var clips = doc.Clips.ToDictionary(c => c.Id);

        // Check individual clips & asset/track compatibility
        foreach (var clip in doc.Clips)
        {
            if (!assets.TryGetValue(clip.AssetId, out var asset))
            {
                errors.Add($"Clip {clip.Id} references missing asset {clip.AssetId}.");
                continue;
            }

            if (!tracks.TryGetValue(clip.TrackId, out var track))
            {
                errors.Add($"Clip {clip.Id} references missing track {clip.TrackId}.");
                continue;
            }

            // Invariant 6: kind compatibility
            // Video assets may live on Video tracks or (when audio is detached) on Audio tracks.
            bool kindOk = asset.Kind switch
            {
                MediaKind.Video => track.Kind is TrackKind.Video or TrackKind.Audio,
                MediaKind.Image => track.Kind == TrackKind.Video,
                MediaKind.Audio => track.Kind == TrackKind.Audio,
                _ => false
            };
            if (!kindOk)
            {
                errors.Add($"Clip {clip.Id} ({asset.Kind}) cannot live on {track.Kind} track {track.Name}.");
            }

            // Invariant 4: TrackStart >= 0
            if (clip.TrackStart < TimeCode.Zero)
            {
                errors.Add($"Clip {clip.Id} has negative TrackStart ({clip.TrackStart}).");
            }

            // Invariant 3: Length > 0; FadeIn + FadeOut <= Length
            if (clip.Length <= TimeCode.Zero)
            {
                errors.Add($"Clip {clip.Id} must have positive Length ({clip.Length}).");
            }
            if (clip.FadeIn < TimeCode.Zero || clip.FadeOut < TimeCode.Zero)
            {
                errors.Add($"Clip {clip.Id} has negative fade duration.");
            }
            if (clip.FadeIn + clip.FadeOut > clip.Length)
            {
                errors.Add($"Clip {clip.Id} fades ({clip.FadeIn + clip.FadeOut}) exceed Length ({clip.Length}).");
            }
            if (!double.IsFinite(clip.Scale) || clip.Scale <= 0.0 || clip.Scale > 8.0)
            {
                errors.Add($"Clip {clip.Id} has invalid Scale ({clip.Scale}).");
            }
            if (!double.IsFinite(clip.OffsetX) || !double.IsFinite(clip.OffsetY) || !double.IsFinite(clip.RotationDegrees))
            {
                errors.Add($"Clip {clip.Id} has non-finite transform offset/rotation.");
            }
            if (!double.IsFinite(clip.Opacity) || clip.Opacity < 0.0 || clip.Opacity > 1.0)
            {
                errors.Add($"Clip {clip.Id} has invalid Opacity ({clip.Opacity}).");
            }
            if (!double.IsFinite(clip.Speed) || clip.Speed < Clip.MinSpeed || clip.Speed > Clip.MaxSpeed)
            {
                errors.Add($"Clip {clip.Id} has invalid Speed ({clip.Speed}).");
            }

            // Invariant 1: SourceIn + SourceSpan <= asset.Duration (exempt for Image)
            if (asset.Kind == MediaKind.Image)
            {
                if (clip.SourceIn != TimeCode.Zero)
                {
                    errors.Add($"Image clip {clip.Id} must have SourceIn == 0.");
                }
            }
            else
            {
                if (clip.SourceIn < TimeCode.Zero)
                {
                    errors.Add($"Clip {clip.Id} has negative SourceIn ({clip.SourceIn}).");
                }
                if (clip.SourceIn + clip.SourceSpan > asset.Duration + TimeCode.FromFlicks(1000))
                {
                    errors.Add($"Clip {clip.Id} source range [{clip.SourceIn}..{clip.SourceIn + clip.SourceSpan}] exceeds asset duration {asset.Duration}.");
                }
            }
        }

        // Invariant 2: Clips per track sorted by TrackStart and non-overlapping
        foreach (var track in doc.Tracks)
        {
            var trackClips = doc.Clips.Where(c => c.TrackId == track.Id).ToList();
            for (int i = 1; i < trackClips.Count; i++)
            {
                var prev = trackClips[i - 1];
                var curr = trackClips[i];
                if (curr.TrackStart < prev.TrackStart)
                {
                    errors.Add($"Track {track.Name} clips are not sorted by TrackStart ({prev.Id} at {prev.TrackStart} before {curr.Id} at {curr.TrackStart}).");
                }
                if (curr.TrackStart < prev.TrackEnd)
                {
                    errors.Add($"Track {track.Name} clips overlap: {prev.Id} ends at {prev.TrackEnd}, {curr.Id} starts at {curr.TrackStart}.");
                }
            }
        }

        // Invariant 5: Transitions
        foreach (var tr in doc.Transitions)
        {
            if (!tracks.TryGetValue(tr.TrackId, out var track))
            {
                errors.Add($"Transition {tr.Id} references missing track {tr.TrackId}.");
                continue;
            }
            if (!clips.TryGetValue(tr.LeftClipId, out var left) || !clips.TryGetValue(tr.RightClipId, out var right))
            {
                errors.Add($"Transition {tr.Id} references missing clip(s).");
                continue;
            }
            if (left.TrackId != tr.TrackId || right.TrackId != tr.TrackId)
            {
                errors.Add($"Transition {tr.Id} clips must be on transition track {tr.TrackId}.");
            }
            if (left.TrackEnd != right.TrackStart)
            {
                errors.Add($"Transition {tr.Id} clips are not adjacent ({left.TrackEnd} != {right.TrackStart}).");
            }
            if (track.Kind == TrackKind.Audio && tr.Type != TransitionType.CrossFade)
            {
                errors.Add($"Audio track transition {tr.Id} must be CrossFade (got {tr.Type}).");
            }
            if (tr.Duration <= TimeCode.Zero)
            {
                errors.Add($"Transition {tr.Id} duration must be positive.");
            }
            var minLen = TimeCode.Min(left.Length, right.Length);
            if (tr.Duration > minLen)
            {
                errors.Add($"Transition {tr.Id} duration ({tr.Duration}) exceeds min neighbor length ({minLen}).");
            }

            var half = tr.Duration / 2;
            if (assets.TryGetValue(left.AssetId, out var leftAsset) && leftAsset.Kind != MediaKind.Image)
            {
                var tailHandle = left.GetTailTimelineHandle(leftAsset);
                if (half > tailHandle)
                {
                    errors.Add($"Transition {tr.Id} needs larger left tail handle ({tailHandle} < {half}).");
                }
            }
            if (assets.TryGetValue(right.AssetId, out var rightAsset) && rightAsset.Kind != MediaKind.Image)
            {
                var headHandle = right.GetHeadTimelineHandle(rightAsset);
                if (half > headHandle)
                {
                    errors.Add($"Transition {tr.Id} needs larger right head handle ({headHandle} < {half}).");
                }
            }
        }

        return errors;
    }

    public static void EnsureValid(TimelineDocument doc)
    {
        var errors = Validate(doc);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Timeline invariant violation:\n- " + string.Join("\n- ", errors));
        }
    }
}
