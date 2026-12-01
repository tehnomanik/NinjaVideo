using System.Globalization;
using System.Text.Json;
using NinjaVideo.Core;

namespace NinjaVideo.Media;

public sealed record ProbeResult(
    MediaAsset Asset,
    bool IsVfr,
    Rational RecommendedProxyFps,
    string FormatName,
    long BitRate);

/// <summary>
/// Crash-isolated ffprobe subprocess wrapper parsing stream/format metadata,
/// displaymatrix rotation -> display dims, colorimetry tags, and VFR heuristics.
/// </summary>
public sealed class FfprobeService
{
    public const int MaxSupportedDimension = 16384;
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tif", ".tiff"
    };
    private static readonly HashSet<string> ImageCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "mjpeg", "webp", "bmp", "tiff", "gif"
    };
    private static readonly Rational[] StandardProxyRates =
    [
        Rational.Fps23_976,
        Rational.Fps24,
        Rational.Fps25,
        Rational.Fps29_97,
        Rational.Fps30,
        Rational.Fps50,
        Rational.Fps59_94,
        Rational.Fps60
    ];

    private readonly string _ffprobePath;

    public FfprobeService(string? ffprobePath = null)
    {
        _ffprobePath = ffprobePath ?? FfmpegLocator.Resolve().FfprobePath;
    }

    public async Task<ProbeResult> ProbeAsync(
        string filePath,
        Guid? assetId = null,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        string fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
            throw new FileNotFoundException($"Media file not found: '{fullPath}'.", fullPath);
        if (info.Length == 0)
            throw new InvalidDataException("Media file is empty (0 bytes).");

        string fingerprint = $"{info.Length}-{info.LastWriteTimeUtc.Ticks}";
        Guid id = assetId ?? Guid.NewGuid();

        string[] args =
        [
            "-hide_banner",
            "-loglevel", "error",
            "-print_format", "json",
            "-show_format",
            "-show_streams",
            fullPath
        ];

        var res = await SubprocessRunner.RunAsync(
            _ffprobePath,
            args,
            cancellationToken,
            timeout ?? TimeSpan.FromSeconds(15)).ConfigureAwait(false);

        if (res.TimedOut)
            throw new TimeoutException($"ffprobe timed out probing '{Path.GetFileName(fullPath)}'.");
        if (res.Cancelled)
            throw new OperationCanceledException(cancellationToken);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.Stdout))
        {
            string err = string.IsNullOrWhiteSpace(res.StderrTail) ? $"exit code {res.ExitCode}" : res.StderrTail;
            throw new InvalidDataException($"ffprobe failed: {err}");
        }

        return ParseJson(fullPath, fingerprint, id, res.Stdout);
    }

    public static ProbeResult ParseJson(string fullPath, string fingerprint, Guid id, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("streams", out var streamsEl) || streamsEl.ValueKind != JsonValueKind.Array || streamsEl.GetArrayLength() == 0)
            throw new InvalidDataException("Media contains no decodable streams.");

        JsonElement? videoStream = null;
        JsonElement? audioStream = null;

        foreach (var s in streamsEl.EnumerateArray())
        {
            string? codecType = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
            if (codecType == "video" && videoStream is null)
            {
                // Skip attached cover art pictures in audio files
                bool isAttachedPic = s.TryGetProperty("disposition", out var disp)
                    && disp.TryGetProperty("attached_pic", out var ap)
                    && ap.TryGetInt32(out int apVal) && apVal == 1;
                if (!isAttachedPic)
                    videoStream = s;
            }
            else if (codecType == "audio" && audioStream is null)
            {
                audioStream = s;
            }
        }

        string formatName = string.Empty;
        double formatDurationSec = 0;
        long bitRate = 0;

        if (root.TryGetProperty("format", out var formatEl))
        {
            if (formatEl.TryGetProperty("format_name", out var fn))
                formatName = fn.GetString() ?? string.Empty;
            if (formatEl.TryGetProperty("duration", out var fd))
                TryParseDouble(fd, out formatDurationSec);
            if (formatEl.TryGetProperty("bit_rate", out var br))
                TryParseLong(br, out bitRate);
        }

        if (videoStream is null && audioStream is null)
            throw new InvalidDataException("Media has neither a usable video nor audio stream.");

        string ext = Path.GetExtension(fullPath);

        if (videoStream is not null)
        {
            var vs = videoStream.Value;
            string codecName = vs.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? "" : "";
            int codedW = vs.TryGetProperty("width", out var wEl) ? wEl.GetInt32() : 0;
            int codedH = vs.TryGetProperty("height", out var hEl) ? hEl.GetInt32() : 0;

            if (codedW <= 0 || codedH <= 0 || codedW > MaxSupportedDimension || codedH > MaxSupportedDimension)
                throw new InvalidDataException($"Unsupported video/image dimensions {codedW}x{codedH}.");

            int rotation = ExtractRotationDegrees(vs);
            bool swapDims = rotation is 90 or 270;
            int displayW = swapDims ? codedH : codedW;
            int displayH = swapDims ? codedW : codedH;

            bool looksLikeImage = ImageExtensions.Contains(ext) ||
                                  (audioStream is null && ImageCodecs.Contains(codecName) && formatDurationSec <= 0.1);

            if (looksLikeImage)
            {
                var imgAsset = new MediaAsset(
                    Id: id,
                    Kind: MediaKind.Image,
                    OriginalPath: fullPath,
                    Fingerprint: fingerprint,
                    Duration: TimeCode.Zero,
                    SourceFps: Rational.Fps30,
                    Width: displayW,
                    Height: displayH,
                    RotationDegrees: rotation,
                    ColorMatrix: "bt709",
                    State: AssetState.Ready,
                    ProxyProgressPercent: 0,
                    ErrorSummary: null,
                    HasAudio: false);

                return new ProbeResult(imgAsset, false, Rational.Fps30, formatName, bitRate);
            }

            double streamDur = 0;
            if (vs.TryGetProperty("duration", out var sd))
                TryParseDouble(sd, out streamDur);
            double durSec = streamDur > 0 ? streamDur : formatDurationSec;
            if (durSec <= 0 || double.IsNaN(durSec) || double.IsInfinity(durSec))
                throw new InvalidDataException("Video stream has missing or zero duration.");

            string avgRaw = vs.TryGetProperty("avg_frame_rate", out var afr) ? afr.GetString() ?? "0/0" : "0/0";
            string rRaw = vs.TryGetProperty("r_frame_rate", out var rfr) ? rfr.GetString() ?? "0/0" : "0/0";

            var (sourceFps, isVfr, proxyFps) = AnalyzeFrameRate(avgRaw, rRaw, formatName);

            string? colorSpace = vs.TryGetProperty("color_space", out var cs) ? NormalizeColorTag(cs.GetString()) : null;
            string? colorPrimaries = vs.TryGetProperty("color_primaries", out var cp) ? NormalizeColorTag(cp.GetString()) : null;
            string? colorTransfer = vs.TryGetProperty("color_transfer", out var ctEl) ? NormalizeColorTag(ctEl.GetString()) : null;

            string colorMatrix = colorSpace ?? ((Math.Max(displayW, displayH) >= 1280 || Math.Min(displayW, displayH) >= 720) ? "bt709" : "smpte170m");

            var videoAsset = new MediaAsset(
                Id: id,
                Kind: MediaKind.Video,
                OriginalPath: fullPath,
                Fingerprint: fingerprint,
                Duration: TimeCode.FromSeconds(durSec),
                SourceFps: sourceFps,
                Width: displayW,
                Height: displayH,
                RotationDegrees: rotation,
                ColorMatrix: colorMatrix,
                State: AssetState.Ready,
                ProxyProgressPercent: 0,
                ErrorSummary: null,
                HasAudio: audioStream is not null,
                ColorPrimaries: colorPrimaries,
                ColorTransfer: colorTransfer);

            return new ProbeResult(videoAsset, isVfr, proxyFps, formatName, bitRate);
        }
        else
        {
            var a = audioStream!.Value;
            double streamDur = 0;
            if (a.TryGetProperty("duration", out var sd))
                TryParseDouble(sd, out streamDur);
            double durSec = streamDur > 0 ? streamDur : formatDurationSec;
            if (durSec <= 0 || double.IsNaN(durSec) || double.IsInfinity(durSec))
                throw new InvalidDataException("Audio stream has missing or zero duration.");

            var audioAsset = new MediaAsset(
                Id: id,
                Kind: MediaKind.Audio,
                OriginalPath: fullPath,
                Fingerprint: fingerprint,
                Duration: TimeCode.FromSeconds(durSec),
                SourceFps: Rational.Fps30,
                Width: 0,
                Height: 0,
                RotationDegrees: 0,
                ColorMatrix: "bt709",
                State: AssetState.Ready,
                ProxyProgressPercent: 0,
                ErrorSummary: null,
                HasAudio: true);

            return new ProbeResult(audioAsset, false, Rational.Fps30, formatName, bitRate);
        }
    }

    internal static int ExtractRotationDegrees(JsonElement videoStream)
    {
        if (videoStream.TryGetProperty("side_data_list", out var sideData) && sideData.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in sideData.EnumerateArray())
            {
                if (item.TryGetProperty("rotation", out var rotEl) && TryParseDouble(rotEl, out double deg))
                {
                    return NormalizeRotation(deg);
                }
            }
        }

        if (videoStream.TryGetProperty("tags", out var tags) &&
            tags.TryGetProperty("rotate", out var rotTag) &&
            TryParseDouble(rotTag, out double tagDeg))
        {
            return NormalizeRotation(tagDeg);
        }

        return 0;
    }

    private static int NormalizeRotation(double degrees)
    {
        int snapped = ((int)Math.Round(degrees / 90.0) * 90) % 360;
        if (snapped < 0) snapped += 360;
        return snapped is 0 or 90 or 180 or 270 ? snapped : 0;
    }

    internal static (Rational SourceFps, bool IsVfr, Rational ProxyFps) AnalyzeFrameRate(
        string avgRaw,
        string rRaw,
        string formatName)
    {
        bool avgOk = TryParseRational(avgRaw, out var avg);
        bool rOk = TryParseRational(rRaw, out var r);

        if (!avgOk && !rOk)
            return (Rational.Fps30, true, Rational.Fps30);

        var primary = avgOk ? avg : r;
        bool isVfr = !avgOk;

        if (avgOk && rOk)
        {
            double dAvg = avg.ToDouble();
            double dR = r.ToDouble();
            double max = Math.Max(dAvg, dR);
            if (max > 0 && Math.Abs(dAvg - dR) / max > 0.01)
                isVfr = true;
        }

        if (!isVfr && primary.ToDouble() is >= 23.0 and <= 61.0)
        {
            // Also check if primary matches a standard rate cleanly, otherwise pick nearest standard
            var nearest = PickNearestStandardRate(primary.ToDouble());
            if (Math.Abs(nearest.ToDouble() - primary.ToDouble()) < 0.05)
                return (primary, false, nearest);
            return (primary, false, primary);
        }

        return (primary, isVfr, PickNearestStandardRate(primary.ToDouble()));
    }

    private static Rational PickNearestStandardRate(double fps)
    {
        Rational best = Rational.Fps30;
        double bestDiff = double.MaxValue;
        foreach (var r in StandardProxyRates)
        {
            double diff = Math.Abs(r.ToDouble() - fps);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = r;
            }
        }
        return best;
    }

    private static bool TryParseRational(string raw, out Rational rational)
    {
        rational = Rational.Fps30;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        int slash = raw.IndexOf('/');
        if (slash > 0)
        {
            if (int.TryParse(raw[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) &&
                int.TryParse(raw[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int den) &&
                num > 0 && den > 0)
            {
                rational = new Rational(num, den);
                return true;
            }
            return false;
        }

        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) && val > 0 && val <= 240)
        {
            int scaled = (int)Math.Round(val * 1000);
            rational = new Rational(scaled, 1000);
            return true;
        }
        return false;
    }

    private static string? NormalizeColorTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim().ToLowerInvariant();
        return s is "unknown" or "unspecified" or "reserved" ? null : s;
    }

    private static bool TryParseDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number)
            return el.TryGetDouble(out value);
        if (el.ValueKind == JsonValueKind.String)
            return double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        value = 0;
        return false;
    }

    private static bool TryParseLong(JsonElement el, out long value)
    {
        if (el.ValueKind == JsonValueKind.Number)
            return el.TryGetInt64(out value);
        if (el.ValueKind == JsonValueKind.String)
            return long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        value = 0;
        return false;
    }
}
