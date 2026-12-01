using System.Text.Json;
using NinjaVideo.Core;
using NinjaVideo.Media;

namespace NinjaVideo.Compositing;

public sealed record ExportPreset(
    string Id,
    string DisplayName,
    int Width,
    int Height,
    Rational Fps,
    int VideoCrf,
    string SoftwarePreset,
    int AudioBitrateKbps,
    bool UseHardware = false,
    string? HardwareEncoderName = null,
    string[]? HardwareEncoderArgs = null)
{
    public string EncoderSummary => UseHardware && !string.IsNullOrWhiteSpace(HardwareEncoderName)
        ? $"Hardware ({HardwareEncoderName})"
        : $"Software (libx264 CRF {VideoCrf})";

    public string PickerLabel => $"{DisplayName} — {Width}×{Height} @ {Fps.ToDouble():0.##} fps · {EncoderSummary}";
}

public static class ExportPresets
{
    public static readonly ExportPreset Web1080p30 = new(
        "web-1080p30", "Web 1080p30", 1920, 1080, Rational.Fps30, 20, "medium", 192);

    public static readonly ExportPreset Web1080p60 = new(
        "web-1080p60", "Web 1080p60", 1920, 1080, Rational.Fps60, 20, "medium", 192);

    public static readonly ExportPreset Light720p30 = new(
        "light-720p30", "Light 720p30", 1280, 720, Rational.Fps30, 23, "fast", 160);

    public static readonly ExportPreset Master4K30 = new(
        "master-4k30", "Master 4K30", 3840, 2160, Rational.Fps30, 18, "medium", 256);

    public static readonly IReadOnlyList<ExportPreset> BaseSoftwarePresets =
    [
        Web1080p30,
        Web1080p60,
        Light720p30,
        Master4K30
    ];

    public static IReadOnlyList<ExportPreset> GetAvailablePresets(HardwareEncoderInfo? hardware)
    {
        if (hardware is null)
            return BaseSoftwarePresets;

        var list = new List<ExportPreset>(BaseSoftwarePresets.Count * 2);
        foreach (var p in BaseSoftwarePresets)
        {
            list.Add(p with
            {
                Id = $"{p.Id}-fast",
                DisplayName = $"{p.DisplayName} (fast)",
                UseHardware = true,
                HardwareEncoderName = hardware.EncoderName,
                HardwareEncoderArgs = hardware.ExportEncoderArgs
            });
            list.Add(p);
        }
        return list;
    }
}

public sealed record ExportJobSpec(
    Guid JobId,
    TimelineDocument Document,
    string DestinationPath,
    string AppDataRoot,
    ExportPreset Preset,
    bool RecordFrameHashes = false,
    string? OutputHashesPath = null,
    TimeCode? RangeStart = null,
    TimeCode? RangeEnd = null)
{
    private static readonly JsonSerializerOptions JsonOpts = ProjectSerializer.CreateOptions(indented: false);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);

    public static ExportJobSpec FromJson(string json) =>
        JsonSerializer.Deserialize<ExportJobSpec>(json, JsonOpts)
        ?? throw new InvalidDataException("ExportJobSpec JSON deserialized to null.");
}

public sealed record ExportIpcEvent(
    string Kind,
    long Frame = 0,
    long TotalFrames = 0,
    double EncodeFps = 0.0,
    double EtaSeconds = 0.0,
    double ElapsedSeconds = 0.0,
    string? OutputPath = null,
    string? ErrorMessage = null,
    string? StderrTail = null)
{
    private static readonly JsonSerializerOptions JsonOpts = ProjectSerializer.CreateOptions(indented: false);

    public string ToJsonLine() => JsonSerializer.Serialize(this, JsonOpts);

    public static ExportIpcEvent? TryParse(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{')
            return null;
        try
        {
            return JsonSerializer.Deserialize<ExportIpcEvent>(line, JsonOpts);
        }
        catch
        {
            return null;
        }
    }
}

public sealed record ExportProgressState(
    Guid JobId,
    string DestinationPath,
    string PresetName,
    long Frame,
    long TotalFrames,
    double EncodeFps,
    double EtaSeconds,
    double ElapsedSeconds,
    bool IsCompleted = false,
    bool IsFailed = false,
    bool IsCancelled = false,
    string? ErrorMessage = null,
    string? StderrTail = null)
{
    public double ProgressFraction => TotalFrames > 0 ? Math.Clamp((double)Frame / TotalFrames, 0.0, 1.0) : 0.0;
    public int ProgressPercent => (int)Math.Round(ProgressFraction * 100.0);
}

public static class ColorimetryHelper
{
    public const int SwsCsItu709 = 1;
    public const int SwsCsItu601 = 5;

    public static int GetSwsColorspace(string? colorMatrix)
    {
        if (string.IsNullOrWhiteSpace(colorMatrix))
            return SwsCsItu709;

        return colorMatrix.Equals("smpte170m", StringComparison.OrdinalIgnoreCase) ||
               colorMatrix.Equals("bt601", StringComparison.OrdinalIgnoreCase) ||
               colorMatrix.Equals("bt470bg", StringComparison.OrdinalIgnoreCase)
            ? SwsCsItu601
            : SwsCsItu709;
    }

    public static bool IsHdrOrBt2020(MediaAsset asset)
    {
        static bool MatchesBt2020OrHdr(string? tag) =>
            !string.IsNullOrWhiteSpace(tag) &&
            (tag.Contains("2020", StringComparison.OrdinalIgnoreCase) ||
             tag.Contains("2084", StringComparison.OrdinalIgnoreCase) ||
             tag.Contains("arib-std-b67", StringComparison.OrdinalIgnoreCase) ||
             tag.Contains("hlg", StringComparison.OrdinalIgnoreCase) ||
             tag.Contains("pq", StringComparison.OrdinalIgnoreCase));

        return MatchesBt2020OrHdr(asset.ColorMatrix) ||
               MatchesBt2020OrHdr(asset.ColorPrimaries) ||
               MatchesBt2020OrHdr(asset.ColorTransfer);
    }

    public static IReadOnlyList<MediaAsset> FindHdrAssets(TimelineDocument doc) =>
        doc.Assets.Where(IsHdrOrBt2020).ToList();
}
