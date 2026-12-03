using System.Buffers.Binary;
using System.Globalization;
using NinjaVideo.Core;

namespace NinjaVideo.Media;

public static class MediaJobs
{
    public static async Task<JobOutcome> RunAudioCacheAsync(
        string ffmpegPath,
        MediaAsset asset,
        MediaCachePaths cachePaths,
        JobExecutionContext ctx)
    {
        if (!asset.HasAudio || asset.Kind == MediaKind.Image)
            return new JobOutcome(true);

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string outPath = cachePaths.GetAudioCachePath(cacheId);
        if (File.Exists(outPath) && new FileInfo(outPath).Length >= 44)
            return new JobOutcome(true);

        string tmpDir = cachePaths.GetTempDir(cacheId);
        Directory.CreateDirectory(tmpDir);
        string tmpFile = Path.Combine(tmpDir, $"audio-{Guid.NewGuid():N}.wav");

        try
        {
            string[] args =
            [
                "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats",
                "-i", asset.OriginalPath,
                "-map", "0:a:0", "-vn",
                "-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2",
                "-y", tmpFile
            ];

            var timeout = ComputeTimeout(asset.Duration, minSeconds: 30);
            var res = await SubprocessRunner.RunAsync(ffmpegPath, args, ctx.CancellationToken, timeout).ConfigureAwait(false);
            if (res.Cancelled) return new JobOutcome(false, ErrorTail: "Cancelled");
            if (res.TimedOut) return new JobOutcome(false, ErrorTail: "Audio cache job timed out.");
            if (res.ExitCode != 0 || !File.Exists(tmpFile) || new FileInfo(tmpFile).Length < 44)
                return new JobOutcome(false, ErrorTail: string.IsNullOrWhiteSpace(res.StderrTail) ? $"exit {res.ExitCode}" : res.StderrTail);

            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.Move(tmpFile, outPath, overwrite: true);
            ctx.ReportProgress(100);
            return new JobOutcome(true);
        }
        finally
        {
            TryDelete(tmpFile);
        }
    }

    public static string? BuildAtempoFilter(double speed)
    {
        double clamped = Math.Clamp(speed, Clip.MinSpeed, Clip.MaxSpeed);
        if (Math.Abs(clamped - 1.0) < 1e-4)
            return null;

        var stages = new List<string>();
        double remaining = clamped;
        while (remaining < 0.5)
        {
            stages.Add("atempo=0.5");
            remaining *= 2.0;
        }
        while (remaining > 100.0)
        {
            stages.Add("atempo=100.0");
            remaining /= 100.0;
        }
        stages.Add($"atempo={remaining.ToString("F6", CultureInfo.InvariantCulture)}");
        return string.Join(',', stages);
    }

    public static async Task<JobOutcome> RunRangeAudioExtractAsync(
        string ffmpegPath,
        MediaAsset asset,
        double startSeconds,
        double durationSeconds,
        string outputWavPath,
        CancellationToken cancellationToken,
        string? audioFilter = null,
        string? inputPathOverride = null)
    {
        if (!asset.HasAudio || asset.Kind == MediaKind.Image)
            return new JobOutcome(true);

        string inputPath = !string.IsNullOrWhiteSpace(inputPathOverride) && File.Exists(inputPathOverride)
            ? inputPathOverride
            : asset.OriginalPath;

        double safeStart = Math.Max(0.0, startSeconds);
        double safeDur = Math.Max(0.1, durationSeconds);
        string startArg = safeStart.ToString("F3", CultureInfo.InvariantCulture);
        string durArg = safeDur.ToString("F3", CultureInfo.InvariantCulture);

        string? dir = Path.GetDirectoryName(outputWavPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var argList = new List<string>
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats",
            "-ss", startArg,
            "-t", durArg,
            "-i", inputPath,
            "-map", "0:a:0", "-vn"
        };
        if (!string.IsNullOrWhiteSpace(audioFilter))
        {
            argList.Add("-af");
            argList.Add(audioFilter);
        }
        argList.AddRange(["-c:a", "pcm_s16le", "-ar", "48000", "-ac", "2", "-y", outputWavPath]);

        int minTimeoutSec = string.IsNullOrWhiteSpace(audioFilter) ? 30 : 120;
        var timeout = ComputeTimeout(TimeCode.FromSeconds(safeDur), minSeconds: minTimeoutSec);
        var res = await SubprocessRunner.RunAsync(ffmpegPath, argList, cancellationToken, timeout).ConfigureAwait(false);
        if (res.Cancelled) return new JobOutcome(false, ErrorTail: "Cancelled");
        if (res.TimedOut) return new JobOutcome(false, ErrorTail: "Export audio range extract timed out.");
        if (res.ExitCode != 0 || !File.Exists(outputWavPath) || new FileInfo(outputWavPath).Length < 44)
            return new JobOutcome(false, ErrorTail: string.IsNullOrWhiteSpace(res.StderrTail) ? $"exit {res.ExitCode}" : res.StderrTail);

        return new JobOutcome(true);
    }

    public static async Task<JobOutcome> RunQuickBinPosterAsync(
        string ffmpegPath,
        MediaAsset asset,
        MediaCachePaths cachePaths,
        JobExecutionContext ctx)
    {
        if (asset.Kind != MediaKind.Video || string.IsNullOrWhiteSpace(asset.Fingerprint) || !File.Exists(asset.OriginalPath))
            return new JobOutcome(true);

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string firstThumb = cachePaths.GetThumbPath(cacheId, 1);
        if (File.Exists(firstThumb) && new FileInfo(firstThumb).Length > 0)
            return new JobOutcome(true);

        string tmpDir = cachePaths.GetTempDir(cacheId);
        Directory.CreateDirectory(tmpDir);
        string tmpFile = Path.Combine(tmpDir, $"poster-{Guid.NewGuid():N}.jpg");
        double seekSec = Math.Min(2.0, Math.Max(0.0, asset.Duration.Seconds * 0.25));

        try
        {
            string[] args =
            [
                "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats",
                "-ss", seekSec.ToString("F3", CultureInfo.InvariantCulture),
                "-i", asset.OriginalPath,
                "-frames:v", "1",
                "-vf", "scale=192:-2",
                "-q:v", "4",
                "-y", tmpFile
            ];

            var res = await SubprocessRunner.RunAsync(ffmpegPath, args, ctx.CancellationToken, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            if (res.Cancelled) return new JobOutcome(false, ErrorTail: "Cancelled");
            if (res.ExitCode != 0 || !File.Exists(tmpFile) || new FileInfo(tmpFile).Length == 0)
                return new JobOutcome(false, ErrorTail: res.StderrTail);

            Directory.CreateDirectory(Path.GetDirectoryName(firstThumb)!);
            File.Move(tmpFile, firstThumb, overwrite: true);
            ctx.ReportProgress(100);
            return new JobOutcome(true);
        }
        finally
        {
            TryDelete(tmpFile);
        }
    }

    public static async Task<JobOutcome> RunWaveformAsync(
        string ffmpegPath,
        MediaAsset asset,
        MediaCachePaths cachePaths,
        JobExecutionContext ctx)
    {
        if (!asset.HasAudio || asset.Kind == MediaKind.Image)
            return new JobOutcome(true);

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string outPath = cachePaths.GetWaveformPath(cacheId);
        if (File.Exists(outPath) && new FileInfo(outPath).Length >= WaveformReader.HeaderSizeBytes)
            return new JobOutcome(true);

        string tmpDir = cachePaths.GetTempDir(cacheId);
        Directory.CreateDirectory(tmpDir);
        string tmpFile = Path.Combine(tmpDir, $"wave-{Guid.NewGuid():N}.bin");

        var peaks = new List<WaveformPeak>(1024);

        try
        {
            string[] args =
            [
                "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats",
                "-i", asset.OriginalPath,
                "-map", "0:a:0", "-vn",
                "-ac", "1", "-ar", "8000",
                "-f", "s16le", "pipe:1"
            ];

            var timeout = ComputeTimeout(asset.Duration, minSeconds: 30);
            var res = await SubprocessRunner.RunAsync(
                ffmpegPath,
                args,
                ctx.CancellationToken,
                timeout,
                stdoutStreamReader: async (stream, ct) =>
                {
                    byte[] buf = new byte[16384];
                    int sampleInBucket = 0;
                    short bucketMin = short.MaxValue;
                    short bucketMax = short.MinValue;
                    bool hasLeftover = false;
                    byte leftover = 0;

                    while (true)
                    {
                        int n = await stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                        if (n <= 0) break;

                        int pos = 0;
                        if (hasLeftover && n > 0)
                        {
                            short s = (short)(leftover | (buf[0] << 8));
                            if (s < bucketMin) bucketMin = s;
                            if (s > bucketMax) bucketMax = s;
                            sampleInBucket++;
                            if (sampleInBucket == 8)
                            {
                                peaks.Add(new WaveformPeak(bucketMin, bucketMax));
                                sampleInBucket = 0;
                                bucketMin = short.MaxValue;
                                bucketMax = short.MinValue;
                            }
                            pos = 1;
                            hasLeftover = false;
                        }

                        while (pos + 1 < n)
                        {
                            short s = BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(pos, 2));
                            pos += 2;
                            if (s < bucketMin) bucketMin = s;
                            if (s > bucketMax) bucketMax = s;
                            sampleInBucket++;
                            if (sampleInBucket == 8)
                            {
                                peaks.Add(new WaveformPeak(bucketMin, bucketMax));
                                sampleInBucket = 0;
                                bucketMin = short.MaxValue;
                                bucketMax = short.MinValue;
                            }
                        }

                        if (pos < n)
                        {
                            leftover = buf[pos];
                            hasLeftover = true;
                        }
                    }

                    if (sampleInBucket > 0)
                    {
                        peaks.Add(new WaveformPeak(bucketMin, bucketMax));
                    }
                }).ConfigureAwait(false);

            if (res.Cancelled) return new JobOutcome(false, ErrorTail: "Cancelled");
            if (res.TimedOut) return new JobOutcome(false, ErrorTail: "Waveform extraction timed out.");
            if (res.ExitCode != 0)
                return new JobOutcome(false, ErrorTail: string.IsNullOrWhiteSpace(res.StderrTail) ? $"exit {res.ExitCode}" : res.StderrTail);

            WaveformReader.WriteFile(tmpFile, peaks);
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.Move(tmpFile, outPath, overwrite: true);
            ctx.ReportProgress(100);
            return new JobOutcome(true);
        }
        finally
        {
            TryDelete(tmpFile);
        }
    }

    public static async Task<JobOutcome> RunProxyTranscodeAsync(
        string ffmpegPath,
        MediaAsset asset,
        Rational targetFps,
        MediaCachePaths cachePaths,
        HardwareEncoderProbe hwProbe,
        bool headOnly,
        JobExecutionContext ctx)
    {
        if (asset.Kind != MediaKind.Video)
            return new JobOutcome(true);

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string finalPath = headOnly ? cachePaths.GetHeadProxyPath(cacheId) : cachePaths.GetProxyPath(cacheId);
        if (File.Exists(finalPath) && new FileInfo(finalPath).Length > 1024)
            return new JobOutcome(true);

        string tmpDir = cachePaths.GetTempDir(cacheId);
        Directory.CreateDirectory(tmpDir);
        string tmpFile = Path.Combine(tmpDir, $"{(headOnly ? "proxy-head" : "proxy")}-{Guid.NewGuid():N}.mkv");

        var probeResult = await hwProbe.ProbeAsync(ctx.CancellationToken).ConfigureAwait(false);
        // Hardware on first attempt when available; fall back to software on retry (attempt > 0).
        HardwareEncoderInfo? hw = (ctx.Attempt == 0) ? probeResult.Hardware : null;

        try
        {
            var args = BuildProxyArgs(asset, targetFps, hw, headOnly, tmpFile, includeColorTags: ctx.Attempt == 0);
            double targetDurationSec = headOnly ? Math.Min(15.0, asset.Duration.Seconds) : asset.Duration.Seconds;
            var timeout = ComputeTimeout(TimeCode.FromSeconds(targetDurationSec), minSeconds: 45);

            var res = await SubprocessRunner.RunAsync(
                ffmpegPath,
                args,
                ctx.CancellationToken,
                timeout,
                onProgress: p =>
                {
                    if (targetDurationSec > 0)
                    {
                        int pct = (int)Math.Clamp((p.OutTimeUs / 1_000_000.0) / targetDurationSec * 100.0, 0, 99);
                        ctx.ReportProgress(pct);
                    }
                }).ConfigureAwait(false);

            if (res.Cancelled) return new JobOutcome(false, hw is not null, hw?.EncoderName ?? "libx264", "Cancelled");
            if (res.TimedOut) return new JobOutcome(false, hw is not null, hw?.EncoderName ?? "libx264", "Proxy transcode timed out.");
            if (res.ExitCode != 0 || !File.Exists(tmpFile) || new FileInfo(tmpFile).Length < 512)
            {
                return new JobOutcome(
                    false,
                    hw is not null,
                    hw?.EncoderName ?? "libx264",
                    string.IsNullOrWhiteSpace(res.StderrTail) ? $"exit {res.ExitCode}" : res.StderrTail);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            File.Move(tmpFile, finalPath, overwrite: true);
            ctx.ReportProgress(100);
            return new JobOutcome(true, hw is not null, hw?.EncoderName ?? "libx264");
        }
        finally
        {
            TryDelete(tmpFile);
        }
    }

    private static readonly HashSet<string> ValidColorSpaces = new(StringComparer.OrdinalIgnoreCase)
    {
        "rgb", "bt709", "fcc", "bt470bg", "smpte170m", "smpte240m", "ycgco",
        "bt2020nc", "bt2020c", "smpte2085", "chroma-derived-nc", "chroma-derived-c", "ictcp"
    };

    private static readonly HashSet<string> ValidColorPrimaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "bt709", "bt470m", "bt470bg", "smpte170m", "smpte240m", "film",
        "bt2020", "smpte428", "smpte431", "smpte432", "jedec-p22"
    };

    private static readonly HashSet<string> ValidColorTransfers = new(StringComparer.OrdinalIgnoreCase)
    {
        "bt709", "gamma22", "gamma28", "smpte170m", "smpte240m", "linear",
        "log100", "log316", "iec61966-2-4", "bt1361e", "iec61966-2-1",
        "bt2020-10", "bt2020-12", "smpte2084", "arib-std-b67"
    };

    public static List<string> BuildProxyArgs(
        MediaAsset asset,
        Rational targetFps,
        HardwareEncoderInfo? hw,
        bool headOnly,
        string outputPath,
        bool includeColorTags = true)
    {
        int gop = Math.Max(1, (int)Math.Round(targetFps.ToDouble()));
        int keyintMin = Math.Max(1, gop / 2);

        var args = new List<string>
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats"
        };

        if (hw is not null)
            args.AddRange(hw.ProxyInputPreArgs);

        args.AddRange(["-i", asset.OriginalPath, "-map", "0:v:0", "-an"]);

        if (headOnly)
            args.AddRange(["-t", "15"]);

        string vf = "scale=-2:'min(540,ih)',format=yuv420p";
        if (hw is not null && hw.ProxyVideoFilterPrefixArgs.Length > 0)
        {
            vf = $"scale=-2:'min(540,ih)',{string.Join(",", hw.ProxyVideoFilterPrefixArgs)}";
        }

        args.AddRange(["-vf", vf, "-fps_mode", "cfr", "-r", targetFps.ToString()]);

        if (hw is not null)
            args.AddRange(hw.ProxyEncoderArgs);
        else
            args.AddRange(HardwareEncoderProbeResult.SoftwareProxyArgs);

        args.AddRange(["-g", gop.ToString(CultureInfo.InvariantCulture), "-keyint_min", keyintMin.ToString(CultureInfo.InvariantCulture)]);

        if (includeColorTags)
        {
            if (!string.IsNullOrWhiteSpace(asset.ColorMatrix))
            {
                string cs = asset.ColorMatrix.Equals("bt601", StringComparison.OrdinalIgnoreCase)
                    ? "smpte170m"
                    : asset.ColorMatrix.Trim().ToLowerInvariant();
                if (ValidColorSpaces.Contains(cs))
                    args.AddRange(["-colorspace", cs]);
            }
            if (!string.IsNullOrWhiteSpace(asset.ColorPrimaries))
            {
                string cp = asset.ColorPrimaries.Trim().ToLowerInvariant();
                if (ValidColorPrimaries.Contains(cp))
                    args.AddRange(["-color_primaries", cp]);
            }
            if (!string.IsNullOrWhiteSpace(asset.ColorTransfer))
            {
                string trc = asset.ColorTransfer.Trim().ToLowerInvariant();
                if (ValidColorTransfers.Contains(trc))
                    args.AddRange(["-color_trc", trc]);
            }
        }

        args.AddRange(["-progress", "pipe:1", "-y", outputPath]);
        return args;
    }

    public static async Task<JobOutcome> RunThumbnailsAsync(
        string ffmpegPath,
        MediaAsset asset,
        MediaCachePaths cachePaths,
        JobExecutionContext ctx)
    {
        if (asset.Kind == MediaKind.Audio)
            return new JobOutcome(true);

        string cacheId = AssetFingerprint.GetCacheId(asset.Fingerprint);
        string thumbsDir = cachePaths.GetThumbsDir(cacheId);
        string completeMarker = Path.Combine(thumbsDir, ".complete");
        string firstThumb = cachePaths.GetThumbPath(cacheId, 1);
        if (File.Exists(completeMarker) && File.Exists(firstThumb) && new FileInfo(firstThumb).Length > 0)
            return new JobOutcome(true);

        string tmpThumbs = Path.Combine(cachePaths.GetTempDir(cacheId), $"thumbs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpThumbs);

        try
        {
            string inputPath;
            string[] args;

            if (asset.Kind == MediaKind.Image)
            {
                inputPath = asset.OriginalPath;
                args =
                [
                    "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats",
                    "-i", inputPath,
                    "-vf", "scale=192:-2",
                    "-frames:v", "1",
                    "-q:v", "4",
                    "-y", Path.Combine(tmpThumbs, "000001.jpg")
                ];
            }
            else
            {
                string proxyPath = cachePaths.GetProxyPath(cacheId);
                string headPath = cachePaths.GetHeadProxyPath(cacheId);
                inputPath = File.Exists(proxyPath) ? proxyPath : (File.Exists(headPath) ? headPath : asset.OriginalPath);
                args =
                [
                    "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats",
                    "-i", inputPath,
                    "-vf", "fps=0.5,scale=192:-2",
                    "-q:v", "4",
                    "-y", Path.Combine(tmpThumbs, "%06d.jpg")
                ];
            }

            var timeout = ComputeTimeout(asset.Duration, minSeconds: 30);
            var res = await SubprocessRunner.RunAsync(ffmpegPath, args, ctx.CancellationToken, timeout).ConfigureAwait(false);
            if (res.Cancelled) return new JobOutcome(false, ErrorTail: "Cancelled");
            if (res.TimedOut) return new JobOutcome(false, ErrorTail: "Thumbnail job timed out.");
            if (res.ExitCode != 0)
                return new JobOutcome(false, ErrorTail: string.IsNullOrWhiteSpace(res.StderrTail) ? $"exit {res.ExitCode}" : res.StderrTail);

            string[] files = Directory.GetFiles(tmpThumbs, "*.jpg");
            if (files.Length == 0)
                return new JobOutcome(false, ErrorTail: "No thumbnail images generated.");

            File.WriteAllText(Path.Combine(tmpThumbs, ".complete"), "ok");

            if (!Directory.Exists(thumbsDir))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(thumbsDir)!);
                Directory.Move(tmpThumbs, thumbsDir);
            }
            else
            {
                foreach (string f in files)
                {
                    string dest = Path.Combine(thumbsDir, Path.GetFileName(f));
                    File.Move(f, dest, overwrite: true);
                }
                File.Move(Path.Combine(tmpThumbs, ".complete"), completeMarker, overwrite: true);
            }

            ctx.ReportProgress(100);
            return new JobOutcome(true);
        }
        finally
        {
            try { if (Directory.Exists(tmpThumbs)) Directory.Delete(tmpThumbs, recursive: true); } catch { }
        }
    }

    private static TimeSpan ComputeTimeout(TimeCode duration, int minSeconds)
    {
        double durSec = Math.Max(0, duration.Seconds);
        return TimeSpan.FromSeconds(Math.Max(minSeconds, durSec * 4.0 + 15.0));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
