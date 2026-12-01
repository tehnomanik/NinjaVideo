using NinjaVideo.Core;
using SkiaSharp;

namespace NinjaVideo.Compositing;

/// <summary>
/// Frame resolution contract shared by preview (proxy, stale-allowed) and export (original, exact).
/// </summary>
public interface IFrameResolver
{
    SKBitmap? ResolveFrame(Guid assetId, TimeCode sourceTime, bool allowStale);
}

public interface ICompositor
{
    void Render(TimelineSnapshot snapshot, TimeCode timelineTime, SKBitmap target, IFrameResolver resolver);
}

public sealed class NullFrameResolver : IFrameResolver
{
    public static readonly NullFrameResolver Instance = new();
    public SKBitmap? ResolveFrame(Guid assetId, TimeCode sourceTime, bool allowStale) => null;
}
