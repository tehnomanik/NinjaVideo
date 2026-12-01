using System.Globalization;
using NinjaVideo.Core;

namespace NinjaVideo.Compositing;

public static class ExportFfmpegBuilder
{
    public static List<string> BuildArgs(
        ExportPreset preset,
        string wavPath,
        string tempMp4Path)
    {
        string videoSize = $"{preset.Width}x{preset.Height}";
        string framerate = $"{preset.Fps.Num}/{preset.Fps.Den}";

        // Explicit full-range BGRA -> TV-range BT.709 YUV420p avoids swscale's BT.601 untagged RGB default.
        string vf = "scale=in_range=full:out_range=tv:out_color_matrix=bt709,format=yuv420p";
        if (preset.UseHardware && string.Equals(preset.HardwareEncoderName, "h264_qsv", StringComparison.OrdinalIgnoreCase))
            vf = "scale=in_range=full:out_range=tv:out_color_matrix=bt709,format=nv12";
        else if (preset.UseHardware && string.Equals(preset.HardwareEncoderName, "h264_vaapi", StringComparison.OrdinalIgnoreCase))
            vf = "scale=in_range=full:out_range=tv:out_color_matrix=bt709,format=nv12,hwupload";

        var args = new List<string>
        {
            "-nostdin",
            "-hide_banner",
            "-loglevel", "error",
            "-nostats"
        };

        if (preset.UseHardware && string.Equals(preset.HardwareEncoderName, "h264_vaapi", StringComparison.OrdinalIgnoreCase))
            args.AddRange(["-vaapi_device", "/dev/dri/renderD128"]);

        args.AddRange([
            "-f", "rawvideo",
            "-pixel_format", "bgra",
            "-video_size", videoSize,
            "-framerate", framerate,
            "-i", "pipe:0",
            "-i", wavPath,
            "-map", "0:v",
            "-map", "1:a",
            "-vf", vf,
            "-colorspace", "bt709",
            "-color_primaries", "bt709",
            "-color_trc", "bt709",
            "-color_range", "tv"
        ]);

        if (preset.UseHardware && preset.HardwareEncoderArgs is { Length: > 0 })
        {
            args.AddRange(preset.HardwareEncoderArgs);
        }
        else
        {
            args.AddRange([
                "-c:v", "libx264",
                "-crf", preset.VideoCrf.ToString(CultureInfo.InvariantCulture),
                "-preset", preset.SoftwarePreset
            ]);
        }

        args.AddRange([
            "-c:a", "aac",
            "-b:a", $"{preset.AudioBitrateKbps}k",
            "-movflags", "+faststart",
            "-progress", "pipe:1",
            "-y", tempMp4Path
        ]);

        return args;
    }

    public static string BuildDefaultOutputPath(string? projectPath, ExportPreset preset, DateTime? now = null)
    {
        string videosDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(videosDir))
        {
            videosDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Videos");
        }
        string outDir = Path.Combine(videosDir, "NinjaVideo");

        string projName = !string.IsNullOrWhiteSpace(projectPath)
            ? Path.GetFileNameWithoutExtension(projectPath)
            : "Untitled";
        projName = SanitizeFileName(projName);
        if (string.IsNullOrWhiteSpace(projName))
            projName = "Untitled";

        string stamp = (now ?? DateTime.Now).ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        return Path.Combine(outDir, $"{projName}-{preset.Id}-{stamp}.mp4");
    }

    public static (string TempWavPath, string TempMp4Path) GetTempExportPaths(string destinationPath, Guid jobId)
    {
        string fullDest = Path.GetFullPath(destinationPath);
        return ($"{fullDest}.nvexport-{jobId:N}.tmp.wav", $"{fullDest}.nvexport-{jobId:N}.tmp.mp4");
    }

    public static long EstimateRequiredBytes(TimelineDocument doc, ExportPreset preset, double? durationOverrideSeconds = null)
    {
        double durSec = Math.Max(1.0, durationOverrideSeconds ?? doc.TotalDuration.Seconds);
        long wavBytes = (long)(durSec * 48000.0 * 4.0);
        double estVideoBps = preset.Width >= 3840 ? 28_000_000.0
            : preset.Width >= 1920 ? (preset.Fps.ToDouble() > 45.0 ? 14_000_000.0 : 9_000_000.0)
            : 5_000_000.0;
        long mp4Bytes = (long)(durSec * ((estVideoBps + preset.AudioBitrateKbps * 1000.0) / 8.0));
        // Temp WAV and MP4 live beside the destination prior to atomic same-volume rename
        return wavBytes + mp4Bytes + 16L * 1024 * 1024;
    }

    public static (bool Ok, string? ErrorMessage) ValidateDestinationAndSpace(
        string destinationPath,
        long estimatedRequiredBytes)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
            return (false, "Export destination path is empty.");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(destinationPath);
        }
        catch (Exception ex)
        {
            return (false, $"Invalid destination path: {ex.Message}");
        }

        string? dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(dir))
            return (false, "Destination path has no parent directory.");

        try
        {
            Directory.CreateDirectory(dir);
            string probeFile = Path.Combine(dir, $".nv-write-check-{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probeFile, [1]);
            File.Delete(probeFile);
        }
        catch (Exception ex)
        {
            return (false, $"Cannot write to '{dir}': {ex.Message}");
        }

        try
        {
            string? root = Path.GetPathRoot(fullPath);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.AvailableFreeSpace < estimatedRequiredBytes)
                {
                    double needMb = estimatedRequiredBytes / (1024.0 * 1024.0);
                    double freeMb = drive.AvailableFreeSpace / (1024.0 * 1024.0);
                    return (false, $"Insufficient disk space on {drive.Name}: needs ~{needMb:F0} MB, only {freeMb:F0} MB free.");
                }
            }
        }
        catch
        {
            // Ignore DriveInfo failures on UNC/virtual paths once write probe succeeded.
        }

        return (true, null);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        return new string(chars).Trim();
    }
}
