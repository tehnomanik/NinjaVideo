using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace NinjaVideo.Core;

public enum MediaKind
{
    Video,
    Audio,
    Image
}

public enum AssetState
{
    Probing,
    Ready,
    Transcoding,
    ReadyWithProxy,
    Failed,
    Quarantined
}

public enum TrackKind
{
    Video,
    Audio
}

public enum TransitionType
{
    CrossFade,
    DipToBlack,
    DipToWhite,
    WipeLeft,
    WipeRight,
    WipeUp,
    WipeDown
}

public enum TransitionEasing
{
    Linear,
    Smoothstep
}

public sealed record ProjectSettings(
    Rational Fps,
    int Width,
    int Height,
    int SampleRate)
{
    public static readonly ProjectSettings Default = new(Rational.Fps30, 1920, 1080, 48000);
}

public sealed record MediaAsset(
    Guid Id,
    MediaKind Kind,
    string OriginalPath,
    string Fingerprint,
    TimeCode Duration,
    Rational SourceFps,
    int Width,
    int Height,
    int RotationDegrees,
    string ColorMatrix,
    [property: JsonIgnore] AssetState State = AssetState.Ready,
    [property: JsonIgnore] int ProxyProgressPercent = 0,
    [property: JsonIgnore] string? ErrorSummary = null,
    bool HasAudio = true,
    string? ColorPrimaries = null,
    string? ColorTransfer = null);

public sealed record Track(
    Guid Id,
    TrackKind Kind,
    string Name,
    double Gain,
    bool Muted,
    bool Locked,
    int HeightPx);

public sealed record Clip(
    Guid Id,
    Guid AssetId,
    Guid TrackId,
    TimeCode SourceIn,
    TimeCode Length,
    TimeCode TrackStart,
    double Gain,
    TimeCode FadeIn,
    TimeCode FadeOut,
    bool MuteSourceAudio,
    double Scale = 1.0,
    double OffsetX = 0.0,
    double OffsetY = 0.0,
    double RotationDegrees = 0.0,
    double Opacity = 1.0,
    bool FillFrame = false,
    double Speed = 1.0)
{
    public const double MinSpeed = 0.02;
    public const double MaxSpeed = 100.0;

    [JsonIgnore]
    public TimeCode TrackEnd => TrackStart + Length;

    [JsonIgnore]
    public double EffectiveSpeed =>
        double.IsFinite(Speed) && Speed > 0.0 ? Math.Clamp(Speed, MinSpeed, MaxSpeed) : 1.0;

    [JsonIgnore]
    public TimeCode SourceSpan =>
        Math.Abs(EffectiveSpeed - 1.0) < 1e-9
            ? Length
            : TimeCode.FromFlicks((long)Math.Round(Length.Flicks * EffectiveSpeed));

    public TimeCode GetTailTimelineHandle(MediaAsset asset)
    {
        if (asset.Kind == MediaKind.Image) return TimeCode.FromSeconds(1_000_000);
        var srcAvail = TimeCode.Max(TimeCode.Zero, asset.Duration - (SourceIn + SourceSpan));
        return Math.Abs(EffectiveSpeed - 1.0) < 1e-9
            ? srcAvail
            : TimeCode.FromFlicks((long)Math.Floor(srcAvail.Flicks / EffectiveSpeed));
    }

    public TimeCode GetHeadTimelineHandle(MediaAsset asset)
    {
        if (asset.Kind == MediaKind.Image) return TimeCode.FromSeconds(1_000_000);
        var srcAvail = TimeCode.Max(TimeCode.Zero, SourceIn);
        return Math.Abs(EffectiveSpeed - 1.0) < 1e-9
            ? srcAvail
            : TimeCode.FromFlicks((long)Math.Floor(srcAvail.Flicks / EffectiveSpeed));
    }
}

public sealed record Transition(
    Guid Id,
    Guid TrackId,
    Guid LeftClipId,
    Guid RightClipId,
    TransitionType Type,
    TimeCode Duration,
    TransitionEasing Easing = TransitionEasing.Linear);

/// <summary>
/// Immutable timeline model. Mutated only on the UI thread via ITimelineCommand objects.
/// Implements structural equality across all collections.
/// </summary>
public sealed record TimelineDocument(
    ProjectSettings Settings,
    ImmutableArray<MediaAsset> Assets,
    ImmutableArray<Track> Tracks,
    ImmutableArray<Clip> Clips,
    ImmutableArray<Transition> Transitions)
{
    public static TimelineDocument CreateEmpty(ProjectSettings? settings = null)
    {
        return new TimelineDocument(
            settings ?? ProjectSettings.Default,
            ImmutableArray<MediaAsset>.Empty,
            ImmutableArray<Track>.Empty,
            ImmutableArray<Clip>.Empty,
            ImmutableArray<Transition>.Empty);
    }

    /// <summary>
    /// Creates the default v1 project layout: V1, A1, A2 tracks.
    /// </summary>
    public static TimelineDocument CreateDefault(ProjectSettings? settings = null)
    {
        var tracks = ImmutableArray.Create(
            new Track(Guid.Parse("00000000-0000-0000-0000-000000000001"), TrackKind.Video, "V1", 1.0, false, false, 72),
            new Track(Guid.Parse("00000000-0000-0000-0000-000000000002"), TrackKind.Audio, "A1", 1.0, false, false, 56),
            new Track(Guid.Parse("00000000-0000-0000-0000-000000000003"), TrackKind.Audio, "A2", 1.0, false, false, 56));

        return new TimelineDocument(
            settings ?? ProjectSettings.Default,
            ImmutableArray<MediaAsset>.Empty,
            tracks,
            ImmutableArray<Clip>.Empty,
            ImmutableArray<Transition>.Empty);
    }

    public TimeCode TotalDuration
    {
        get
        {
            TimeCode max = TimeCode.Zero;
            foreach (var clip in Clips)
            {
                if (clip.TrackEnd > max) max = clip.TrackEnd;
            }
            return max;
        }
    }

    public bool Equals(TimelineDocument? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return Equals(Settings, other.Settings)
            && Assets.AsSpan().SequenceEqual(other.Assets.AsSpan())
            && Tracks.AsSpan().SequenceEqual(other.Tracks.AsSpan())
            && Clips.AsSpan().SequenceEqual(other.Clips.AsSpan())
            && Transitions.AsSpan().SequenceEqual(other.Transitions.AsSpan());
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Settings);
        foreach (var a in Assets) hash.Add(a);
        foreach (var t in Tracks) hash.Add(t);
        foreach (var c in Clips) hash.Add(c);
        foreach (var tr in Transitions) hash.Add(tr);
        return hash.ToHashCode();
    }
}

/// <summary>
/// Immutable MVCC snapshot published for lock-free consumption by engine threads.
/// </summary>
public sealed record TimelineSnapshot(long Version, TimelineDocument Document);
