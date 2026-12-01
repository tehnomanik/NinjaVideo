using NinjaVideo.Core;
using SkiaSharp;

namespace NinjaVideo.Compositing;

/// <summary>
/// Deterministic CPU raster compositor (SkiaSharp, single-pass bottom->top video layers,
/// aspect-preserving letterbox, fades, and still images). Shared by preview and export.
/// </summary>
public sealed class Compositor : ICompositor
{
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

            MediaAsset? asset = null;
            for (int ai = 0; ai < assets.Length; ai++)
            {
                if (assets[ai].Id == activeClip.AssetId)
                {
                    asset = assets[ai];
                    break;
                }
            }
            if (asset is null) continue;

            activeLayers++;
            TimeCode sourceTime = asset.Kind == MediaKind.Image
                ? TimeCode.Zero
                : activeClip.SourceIn + (timelineTime - activeClip.TrackStart);

            using var resolved = resolver.ResolveVideoFrame(asset, sourceTime, snapshot.Version, allowStale: true);
            if (!resolved.IsValid)
            {
                anyStale = true;
                worstStaleMs = Math.Max(worstStaleMs, 100.0);
                continue;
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
            float alpha = ComputeClipVideoAlpha(activeClip, timelineTime);
            if (alpha <= 0.001f) continue;

            paint.Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)Math.Round(alpha * 255f), 0, 255));
            var dstRect = ComputeLetterboxRect(resolved.Width, resolved.Height, target.Width, target.Height);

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

        return new CompositorRenderInfo(anyStale, worstStaleMs, activeLayers, drawnLayers);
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
        if (fadeIn > 0.0 && rel < fadeIn)
            alpha *= (float)Math.Clamp(rel / fadeIn, 0.0, 1.0);
        if (fadeOut > 0.0 && rel > len - fadeOut)
            alpha *= (float)Math.Clamp((len - rel) / fadeOut, 0.0, 1.0);
        return alpha;
    }
}
