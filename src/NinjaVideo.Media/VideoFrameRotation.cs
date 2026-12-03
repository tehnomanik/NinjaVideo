using Sdcb.FFmpeg.Raw;

namespace NinjaVideo.Media;

/// <summary>
/// Shared pixel rotation, preview downscale sizing, and color-range helpers for FFmpeg BGRA buffers.
/// </summary>
public static unsafe class VideoFrameRotation
{
    public static bool IsFullRangePixelFormat(AVPixelFormat fmt) =>
        fmt is AVPixelFormat.Yuvj420p or AVPixelFormat.Yuvj422p or AVPixelFormat.Yuvj444p or AVPixelFormat.Yuvj440p;

    public static (int Width, int Height) ComputePreviewScaleSize(
        int srcWidth,
        int srcHeight,
        int maxWidth = 960,
        int maxHeight = 540)
    {
        if (srcWidth <= 0 || srcHeight <= 0)
            return (Math.Max(2, srcWidth), Math.Max(2, srcHeight));

        if (srcWidth <= maxWidth && srcHeight <= maxHeight)
            return (srcWidth, srcHeight);

        double scale = Math.Min((double)maxWidth / srcWidth, (double)maxHeight / srcHeight);
        int dw = Math.Max(2, ((int)Math.Round(srcWidth * scale)) & ~1);
        int dh = Math.Max(2, ((int)Math.Round(srcHeight * scale)) & ~1);
        return (dw, dh);
    }

    /// <summary>
    /// Rotates a BGRA buffer according to FFmpeg/ISO display_rotation counter-clockwise degrees (90, 180, 270).
    /// </summary>
    public static PinnedFrameBuffer RotateBgraBuffer(GlobalFramePool pool, PinnedFrameBuffer src, int rotationDegrees)
    {
        int sw = src.Width;
        int sh = src.Height;
        bool swap = rotationDegrees is 90 or 270;
        int dw = swap ? sh : sw;
        int dh = swap ? sw : sh;

        var dst = pool.Rent(dw, dh, src.PtsSeconds, src.DurationSeconds, src.SnapshotVersion);
        uint* sPtr = (uint*)src.DataPtr;
        uint* dPtr = (uint*)dst.DataPtr;
        int sStridePx = src.Stride >> 2;
        int dStridePx = dst.Stride >> 2;

        switch (rotationDegrees)
        {
            case 270:
                for (int sy = 0; sy < sh; sy++)
                {
                    uint* row = sPtr + sy * sStridePx;
                    int dx = sh - 1 - sy;
                    for (int sx = 0; sx < sw; sx++)
                        dPtr[sx * dStridePx + dx] = row[sx];
                }
                break;

            case 90:
                for (int sy = 0; sy < sh; sy++)
                {
                    uint* row = sPtr + sy * sStridePx;
                    for (int sx = 0; sx < sw; sx++)
                        dPtr[(sw - 1 - sx) * dStridePx + sy] = row[sx];
                }
                break;

            case 180:
                for (int sy = 0; sy < sh; sy++)
                {
                    uint* sRow = sPtr + sy * sStridePx;
                    uint* dRow = dPtr + (dh - 1 - sy) * dStridePx;
                    for (int sx = 0; sx < sw; sx++)
                        dRow[dw - 1 - sx] = sRow[sx];
                }
                break;

            default:
                for (int sy = 0; sy < sh; sy++)
                {
                    Buffer.MemoryCopy(
                        sPtr + sy * sStridePx,
                        dPtr + sy * dStridePx,
                        (long)dst.Stride,
                        Math.Min(src.Stride, dst.Stride));
                }
                break;
        }

        return dst;
    }
}
