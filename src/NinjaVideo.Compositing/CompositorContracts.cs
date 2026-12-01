using NinjaVideo.Core;
using NinjaVideo.Media;
using SkiaSharp;

namespace NinjaVideo.Compositing;

/// <summary>
/// Borrowed frame returned by IFrameResolver. Disposing releases any pinned buffer reference.
/// </summary>
public readonly struct ResolvedFrame : IDisposable
{
    public ResolvedFrame(PinnedFrameBuffer pinned, bool isStale)
    {
        PinnedBuffer = pinned;
        StillBitmap = null;
        IsStale = isStale;
    }

    public ResolvedFrame(SKBitmap stillBitmap)
    {
        PinnedBuffer = null;
        StillBitmap = stillBitmap;
        IsStale = false;
    }

    public PinnedFrameBuffer? PinnedBuffer { get; }
    public SKBitmap? StillBitmap { get; }
    public bool IsStale { get; }
    public bool IsValid => PinnedBuffer is not null || StillBitmap is not null;

    public double PtsSeconds => PinnedBuffer?.PtsSeconds ?? 0.0;
    public int Width => PinnedBuffer?.Width ?? StillBitmap?.Width ?? 0;
    public int Height => PinnedBuffer?.Height ?? StillBitmap?.Height ?? 0;

    public void Dispose()
    {
        PinnedBuffer?.Release();
    }
}

/// <summary>
/// Frame resolution contract shared by preview (proxy, stale-allowed) and export (original, exact).
/// </summary>
public interface IFrameResolver
{
    ResolvedFrame ResolveVideoFrame(MediaAsset asset, TimeCode sourceTime, long snapshotVersion, bool allowStale);

    ResolvedFrame ResolveVideoFrame(MediaAsset asset, TimeCode sourceTime, long snapshotVersion, bool allowStale, Guid streamKey)
        => ResolveVideoFrame(asset, sourceTime, snapshotVersion, allowStale);
}

public interface ICompositor
{
    CompositorRenderInfo Render(TimelineSnapshot snapshot, TimeCode timelineTime, SKBitmap target, IFrameResolver resolver);
}

public readonly record struct CompositorRenderInfo(
    bool UsedStaleFrame,
    double WorstStaleMs,
    int ActiveVideoLayers,
    int DrawnVideoLayers = 0);

public sealed class NullFrameResolver : IFrameResolver
{
    public static readonly NullFrameResolver Instance = new();

    public ResolvedFrame ResolveVideoFrame(MediaAsset asset, TimeCode sourceTime, long snapshotVersion, bool allowStale) => default;
}
