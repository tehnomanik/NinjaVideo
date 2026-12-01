using NinjaVideo.Core;
using NinjaVideo.Media;

namespace NinjaVideo.Compositing;

/// <summary>
/// Computes peak-normalization linear clip gain (clamped up to 4.0x / ~+12 dB) from cached
/// wave.bin peak buckets over [clip.SourceIn, clip.SourceIn + clip.Length].
/// </summary>
public static class AudioPeakNormalizer
{
    public const double DefaultTargetPeakLinear = 0.89125094; // -1.0 dBFS headroom
    public const double MaxNormalizeGain = 4.0;

    public static double ComputeNormalizedGain(
        MediaCachePaths cachePaths,
        MediaAsset asset,
        Clip clip,
        double targetPeakLinear = DefaultTargetPeakLinear)
    {
        if (!asset.HasAudio || asset.Kind == MediaKind.Image || string.IsNullOrWhiteSpace(asset.Fingerprint))
            return clip.Gain;

        string wavePath = cachePaths.GetWaveformPath(AssetFingerprint.GetCacheId(asset.Fingerprint));
        if (!File.Exists(wavePath))
            return clip.Gain;

        using var reader = WaveformReader.Open(wavePath);
        double startSec = Math.Max(0.0, clip.SourceIn.Seconds);
        double endSec = Math.Max(startSec + 0.01, (clip.SourceIn + clip.Length).Seconds);
        var peak = reader.QueryRange(startSec, endSec);

        int peakAbs = Math.Max(Math.Abs((int)peak.Min), Math.Abs((int)peak.Max));
        if (peakAbs <= 8)
            return clip.Gain; // Effectively digital silence; avoid boosting noise floor

        double peakNorm = peakAbs / 32768.0;
        double gain = targetPeakLinear / peakNorm;
        return Math.Round(Math.Clamp(gain, 0.1, MaxNormalizeGain), 2);
    }
}
