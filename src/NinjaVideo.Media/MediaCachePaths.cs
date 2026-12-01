using NinjaVideo.Core;

namespace NinjaVideo.Media;

public static class ThumbTimeMapping
{
    public const double IntervalSeconds = 2.0;

    /// <summary>
    /// Maps a 1-based filmstrip JPEG index (%06d.jpg from fps=0.5) to its exact source time in seconds.
    /// Frame 1 = 0.0 s, Frame 2 = 2.0 s, Frame n = 2*(n-1) s.
    /// </summary>
    public static double GetSourceTimeSeconds(int oneBasedIndex)
    {
        if (oneBasedIndex < 1)
            throw new ArgumentOutOfRangeException(nameof(oneBasedIndex), "Thumbnail index is 1-based.");
        return (oneBasedIndex - 1) * IntervalSeconds;
    }

    public static int GetOneBasedIndexForTime(double sourceSeconds)
    {
        if (sourceSeconds <= 0) return 1;
        return (int)Math.Floor(sourceSeconds / IntervalSeconds) + 1;
    }
}

/// <summary>
/// Global fingerprint-keyed media cache paths.
/// </summary>
public sealed class MediaCachePaths
{
    private readonly AppDataPaths _paths;

    public MediaCachePaths(AppDataPaths? paths = null)
    {
        _paths = paths ?? new AppDataPaths();
    }

    public AppDataPaths AppPaths => _paths;

    public string GetAssetCacheDir(string assetCacheId) =>
        Path.Combine(_paths.CacheDir, assetCacheId);

    public string GetTempDir(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "tmp");

    public string GetProxyPath(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "proxy.mkv");

    public string GetHeadProxyPath(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "proxy-head.mkv");

    public string GetAudioCachePath(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "audio.wav");

    public string GetThumbsDir(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "thumbs");

    public string GetThumbPath(string assetCacheId, int oneBasedIndex) =>
        Path.Combine(GetThumbsDir(assetCacheId), $"{oneBasedIndex:D6}.jpg");

    public string GetWaveformPath(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "wave.bin");
}
