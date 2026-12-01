using NinjaVideo.Core;
using NinjaVideo.Media;
using SkiaSharp;

namespace NinjaVideo.Compositing;

/// <summary>
/// Exports a single still PNG frame at any timeline timestamp using the exact full-resolution
/// Compositor + ExportResolver pipeline (falling back cleanly to atomic write).
/// </summary>
public static class FrameSnapshotExporter
{
    public static void ExportFramePng(
        TimelineDocument doc,
        TimeCode timelineTime,
        string outputPngPath,
        int? widthOverride = null,
        int? heightOverride = null)
    {
        if (string.IsNullOrWhiteSpace(outputPngPath))
            throw new ArgumentException("Output PNG path cannot be empty.", nameof(outputPngPath));

        int width = Math.Max(2, widthOverride ?? doc.Settings.Width);
        int height = Math.Max(2, heightOverride ?? doc.Settings.Height);
        string fullOut = Path.GetFullPath(outputPngPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
        string tmpPng = $"{fullOut}.nvsnap-{Guid.NewGuid():N}.tmp";

        try
        {
            using var pool = new GlobalFramePool(budgetBytes: 256L * 1024 * 1024);
            using var resolver = new ExportResolver(pool);
            using var compositor = new Compositor();
            using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);

            compositor.Render(new TimelineSnapshot(1, doc), timelineTime, bmp, resolver);

            using var image = SKImage.FromBitmap(bmp);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null)
                throw new InvalidOperationException("Failed to encode snapshot PNG.");

            using (var fs = new FileStream(tmpPng, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoded.SaveTo(fs);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmpPng, fullOut, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmpPng)) File.Delete(tmpPng); } catch { }
        }
    }
}
