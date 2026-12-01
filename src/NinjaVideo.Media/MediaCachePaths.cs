using NinjaVideo.Core;

namespace NinjaVideo.Media;

/// <summary>
/// Global fingerprint-keyed media cache paths (populated in M1).
/// </summary>
public sealed class MediaCachePaths
{
    private readonly AppDataPaths _paths;

    public MediaCachePaths(AppDataPaths? paths = null)
    {
        _paths = paths ?? new AppDataPaths();
    }

    public string GetAssetCacheDir(string assetCacheId) =>
        Path.Combine(_paths.CacheDir, assetCacheId);

    public string GetProxyPath(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "proxy.mkv");

    public string GetHeadProxyPath(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "proxy-head.mkv");

    public string GetAudioCachePath(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "audio.wav");

    public string GetWaveformPath(string assetCacheId) =>
        Path.Combine(GetAssetCacheDir(assetCacheId), "wave.bin");
}
