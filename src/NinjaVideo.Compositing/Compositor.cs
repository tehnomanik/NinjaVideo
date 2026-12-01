using NinjaVideo.Core;
using SkiaSharp;

namespace NinjaVideo.Compositing;

/// <summary>
/// Deterministic CPU raster compositor (SkiaSharp, single-pass bottom->top video layers,
/// aspect-preserving letterbox, fades, centered transitions, and still images). Shared by preview and export.
/// </summary>
public sealed class Compositor : ICompositor, IDisposable
{
    private readonly object _scratchLock = new();
    private SKBitmap? _scratchA;
    private SKBitmap? _scratchB;
    private SKBitmap? _scratchBlend;

    public CompositorRenderInfo Render(
        TimelineSnapshot snapshot,
        TimeCode timelineTime,
        SKBitmap target,
        IFrameResolver resolver)
    {
        using var canvas = new SKCanvas(target);
        canvas.Clear(SKColors.Black);

        var doc = snapshot.Document;
        var assets = doc.Assets;
        var tracks = doc.Tracks;
        var clips = doc.Clips;
        var transitions = doc.Transitions;

        bool anyStale = false;
        double worstStaleMs = 0.0;
        int activeLayers = 0;
        int drawnLayers = 0;

        using var paint = new SKPaint
        {
            FilterQuality = SKFilterQuality.Low,
            IsAntialias = false
        };

        // Iterate video tracks bottom -> top (V1, V2, ...)
        for (int ti = 0; ti < tracks.Length; ti++)
        {
            var track = tracks[ti];
            if (track.Kind != TrackKind.Video) continue;

            // Check if an active centered transition spans timelineTime on this track
            Transition? activeTr = null;
            Clip? trLeft = null;
            Clip? trRight = null;
            for (int ri = 0; ri < transitions.Length; ri++)
            {
                var tr = transitions[ri];
                if (tr.TrackId != track.Id) continue;
                var left = FindClipById(clips, tr.LeftClipId);
                var right = FindClipById(clips, tr.RightClipId);
                if (left is null || right is null) continue;

                var half = tr.Duration / 2;
                var w0 = left.TrackEnd - half;
                var w1 = left.TrackEnd + half;
                if (timelineTime >= w0 && timelineTime < w1)
                {
                    activeTr = tr;
                    trLeft = left;
                    trRight = right;
                    break;
                }
            }

            if (activeTr is not null && trLeft is not null && trRight is not null)
            {
                var leftAsset = FindAssetById(assets, trLeft.AssetId);
                var rightAsset = FindAssetById(assets, trRight.AssetId);
                if (leftAsset is null || rightAsset is null) continue;

                var w0 = trLeft.TrackEnd - (activeTr.Duration / 2);
                double p = Math.Clamp((timelineTime - w0).Seconds / Math.Max(1e-9, activeTr.Duration.Seconds), 0.0, 1.0);
                int prevDrawn = drawnLayers;

                using var resA = ResolveClipFrame(
                    trLeft, leftAsset, timelineTime, snapshot.Version, resolver,
                    ref anyStale, ref worstStaleMs, ref activeLayers, ref drawnLayers, out float alphaA);
                using var resB = ResolveClipFrame(
                    trRight, rightAsset, timelineTime, snapshot.Version, resolver,
                    ref anyStale, ref worstStaleMs, ref activeLayers, ref drawnLayers, out float alphaB);

                bool directA = CanBlendDirect(resA, alphaA, target.Width, target.Height);
                bool directB = CanBlendDirect(resB, alphaB, target.Width, target.Height);

                if (directA && directB && prevDrawn == 0)
                {
                    BlendDirectToBitmap(activeTr.Type, resA.PinnedBuffer!, resB.PinnedBuffer!, target, p, activeTr.Easing);
                    continue;
                }

                lock (_scratchLock)
                {
                    EnsureScratchBitmapsLocked(target.Width, target.Height);

                    if (directA && directB)
                    {
                        BlendDirectToBitmap(activeTr.Type, resA.PinnedBuffer!, resB.PinnedBuffer!, _scratchBlend!, p, activeTr.Easing);
                        paint.Color = SKColors.White;
                        canvas.DrawBitmap(_scratchBlend!, 0, 0, paint);
                        continue;
                    }

                    using (var canvasA = new SKCanvas(_scratchA!))
                    {
                        canvasA.Clear(SKColors.Black);
                        DrawResolvedToCanvas(canvasA, target.Width, target.Height, resA, alphaA, paint);
                    }

                    using (var canvasB = new SKCanvas(_scratchB!))
                    {
                        canvasB.Clear(SKColors.Black);
                        DrawResolvedToCanvas(canvasB, target.Width, target.Height, resB, alphaB, paint);
                    }

                    if (prevDrawn == 0)
                    {
                        TransitionBlender.Blend(activeTr.Type, _scratchA!, _scratchB!, target, p, activeTr.Easing);
                    }
                    else
                    {
                        TransitionBlender.Blend(activeTr.Type, _scratchA!, _scratchB!, _scratchBlend!, p, activeTr.Easing);
                        paint.Color = SKColors.White;
                        canvas.DrawBitmap(_scratchBlend!, 0, 0, paint);
                    }
                }
                continue;
            }

            Clip? activeClip = null;
            for (int ci = 0; ci < clips.Length; ci++)
            {
                var c = clips[ci];
                if (c.TrackId == track.Id && timelineTime >= c.TrackStart && timelineTime < c.TrackEnd)
                {
                    activeClip = c;
                    break;
                }
            }

            if (activeClip is null) continue;

            var asset = FindAssetById(assets, activeClip.AssetId);
            if (asset is null) continue;

            RenderClipToCanvas(
                canvas, target.Width, target.Height,
                activeClip, asset, timelineTime, snapshot.Version, resolver, paint,
                ref anyStale, ref worstStaleMs, ref activeLayers, ref drawnLayers);
        }

        return new CompositorRenderInfo(anyStale, worstStaleMs, activeLayers, drawnLayers);
    }

    private static ResolvedFrame ResolveClipFrame(
        Clip clip,
        MediaAsset asset,
        TimeCode timelineTime,
        long snapshotVersion,
        IFrameResolver resolver,
        ref bool anyStale,
        ref double worstStaleMs,
        ref int activeLayers,
        ref int drawnLayers,
        out float alpha)
    {
        activeLayers++;
        TimeCode sourceTime = asset.Kind == MediaKind.Image
            ? TimeCode.Zero
            : TimeCode.Max(TimeCode.Zero, clip.SourceIn + (timelineTime - clip.TrackStart));

        var resolved = resolver.ResolveVideoFrame(asset, sourceTime, snapshotVersion, allowStale: true, clip.Id);
        if (!resolved.IsValid)
        {
            anyStale = true;
            worstStaleMs = Math.Max(worstStaleMs, 100.0);
            alpha = 0f;
            return resolved;
        }

        if (resolved.IsStale)
        {
            double staleMs = Math.Abs(sourceTime.Seconds - resolved.PtsSeconds) * 1000.0;
            if (staleMs > 40.0)
            {
                anyStale = true;
                if (staleMs > worstStaleMs) worstStaleMs = staleMs;
            }
        }

        drawnLayers++;
        alpha = ComputeClipVideoAlpha(clip, timelineTime);
        return resolved;
    }

    private static bool CanBlendDirect(in ResolvedFrame frame, float alpha, int dstWidth, int dstHeight) =>
        frame.PinnedBuffer is { } buf &&
        alpha >= 0.999f &&
        buf.Width == dstWidth &&
        buf.Height == dstHeight;

    private static unsafe void BlendDirectToBitmap(
        TransitionType type,
        NinjaVideo.Media.PinnedFrameBuffer bufA,
        NinjaVideo.Media.PinnedFrameBuffer bufB,
        SKBitmap target,
        double progress,
        TransitionEasing easing)
    {
        TransitionBlender.BlendPixels(
            type,
            (byte*)bufA.DataPtr, bufA.Stride,
            (byte*)bufB.DataPtr, bufB.Stride,
            (byte*)target.GetPixels(), target.RowBytes,
            target.Width, target.Height,
            progress,
            easing);
    }

    private static void DrawResolvedToCanvas(
        SKCanvas canvas,
        int dstWidth,
        int dstHeight,
        in ResolvedFrame resolved,
        float alpha,
        SKPaint paint)
    {
        if (!resolved.IsValid || alpha <= 0.001f) return;

        paint.Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)Math.Round(alpha * 255f), 0, 255));
        var dstRect = ComputeLetterboxRect(resolved.Width, resolved.Height, dstWidth, dstHeight);

        if (resolved.PinnedBuffer is not null)
        {
            using var wrapper = new SKBitmap();
            var info = new SKImageInfo(resolved.PinnedBuffer.Width, resolved.PinnedBuffer.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            wrapper.InstallPixels(info, resolved.PinnedBuffer.DataPtr, resolved.PinnedBuffer.Stride);
            canvas.DrawBitmap(wrapper, dstRect, paint);
        }
        else if (resolved.StillBitmap is not null)
        {
            canvas.DrawBitmap(resolved.StillBitmap, dstRect, paint);
        }
    }

    private static void RenderClipToCanvas(
        SKCanvas canvas,
        int dstWidth,
        int dstHeight,
        Clip clip,
        MediaAsset asset,
        TimeCode timelineTime,
        long snapshotVersion,
        IFrameResolver resolver,
        SKPaint paint,
        ref bool anyStale,
        ref double worstStaleMs,
        ref int activeLayers,
        ref int drawnLayers)
    {
        using var resolved = ResolveClipFrame(
            clip, asset, timelineTime, snapshotVersion, resolver,
            ref anyStale, ref worstStaleMs, ref activeLayers, ref drawnLayers, out float alpha);
        DrawResolvedToCanvas(canvas, dstWidth, dstHeight, resolved, alpha, paint);
    }

    private void EnsureScratchBitmapsLocked(int width, int height)
    {
        if (_scratchA is not null && _scratchA.Width == width && _scratchA.Height == height)
            return;

        _scratchA?.Dispose();
        _scratchB?.Dispose();
        _scratchBlend?.Dispose();
        _scratchA = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _scratchB = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _scratchBlend = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
    }

    private static Clip? FindClipById(System.Collections.Immutable.ImmutableArray<Clip> clips, Guid id)
    {
        for (int i = 0; i < clips.Length; i++)
            if (clips[i].Id == id) return clips[i];
        return null;
    }

    private static MediaAsset? FindAssetById(System.Collections.Immutable.ImmutableArray<MediaAsset> assets, Guid id)
    {
        for (int i = 0; i < assets.Length; i++)
            if (assets[i].Id == id) return assets[i];
        return null;
    }

    public static SKRect ComputeLetterboxRect(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
            return SKRect.Empty;

        float srcAspect = (float)srcWidth / srcHeight;
        float dstAspect = (float)dstWidth / dstHeight;

        float w, h;
        if (srcAspect > dstAspect)
        {
            w = dstWidth;
            h = dstWidth / srcAspect;
        }
        else
        {
            h = dstHeight;
            w = dstHeight * srcAspect;
        }

        float x = (dstWidth - w) * 0.5f;
        float y = (dstHeight - h) * 0.5f;
        return new SKRect(x, y, x + w, y + h);
    }

    private static float ComputeClipVideoAlpha(Clip clip, TimeCode t)
    {
        double rel = (t - clip.TrackStart).Seconds;
        double len = clip.Length.Seconds;
        double fadeIn = clip.FadeIn.Seconds;
        double fadeOut = clip.FadeOut.Seconds;

        float alpha = 1.0f;
        if (fadeIn > 0.0 && rel >= 0.0 && rel < fadeIn)
            alpha *= (float)Math.Clamp(rel / fadeIn, 0.0, 1.0);
        if (fadeOut > 0.0 && rel > len - fadeOut)
            alpha *= (float)Math.Clamp((len - rel) / fadeOut, 0.0, 1.0);
        return alpha;
    }

    public void Dispose()
    {
        lock (_scratchLock)
        {
            _scratchA?.Dispose();
            _scratchB?.Dispose();
            _scratchBlend?.Dispose();
            _scratchA = null;
            _scratchB = null;
            _scratchBlend = null;
        }
    }
}
