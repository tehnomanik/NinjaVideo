namespace NinjaVideo.Media;

public sealed record HardwareEncoderInfo(
    string EncoderName,
    string[] ProxyInputPreArgs,
    string[] ProxyVideoFilterPrefixArgs,
    string[] ProxyEncoderArgs,
    string[] ExportEncoderArgs,
    long AchievedTestBitrateBps);

public sealed record HardwareEncoderProbeResult(
    HardwareEncoderInfo? Hardware,
    string ProbeLog)
{
    public bool HasHardware => Hardware is not null;

    public static readonly string[] SoftwareProxyArgs =
    [
        "-c:v", "libx264", "-preset", "ultrafast", "-tune", "fastdecode", "-crf", "23"
    ];
}

/// <summary>
/// Probes available hardware H.264 encoders once per session (reused by both proxy transcodes and export fast twins).
/// Validates quality args via a ~1s synthetic encode so driver-default bitrate caps are caught.
/// </summary>
public sealed class HardwareEncoderProbe
{
    private readonly string _ffmpegPath;
    private HardwareEncoderProbeResult? _cached;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public HardwareEncoderProbe(string? ffmpegPath = null)
    {
        _ffmpegPath = ffmpegPath ?? FfmpegLocator.Resolve().FfmpegPath;
    }

    public async Task<HardwareEncoderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (_cached is not null) return _cached;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cached is not null) return _cached;

            var listRes = await SubprocessRunner.RunAsync(
                _ffmpegPath,
                ["-nostdin", "-hide_banner", "-encoders"],
                cancellationToken,
                TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            string encodersOut = listRes.Stdout;
            var candidates = GetPlatformCandidates();

            string tempOut = Path.Combine(Path.GetTempPath(), $"nv-hwprobe-{Guid.NewGuid():N}.mkv");
            try
            {
                foreach (var c in candidates)
                {
                    if (!encodersOut.Contains(c.EncoderName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var args = BuildProbeTestArgs(c, tempOut);

                    var testRes = await SubprocessRunner.RunAsync(
                        _ffmpegPath,
                        args,
                        cancellationToken,
                        TimeSpan.FromSeconds(12)).ConfigureAwait(false);

                    if (testRes.ExitCode == 0 && File.Exists(tempOut))
                    {
                        long bytes = new FileInfo(tempOut).Length;
                        long bps = bytes * 8; // 1 second clip
                        if (bytes > 4096)
                        {
                            var info = new HardwareEncoderInfo(
                                c.EncoderName,
                                c.ProxyInputPreArgs,
                                c.ProxyFilterPrefixArgs,
                                c.ProxyEncoderArgs,
                                c.ExportEncoderArgs,
                                bps);

                            _cached = new HardwareEncoderProbeResult(
                                info,
                                $"Probed hardware encoder '{c.EncoderName}' (1s test bitrate {bps / 1000} kbps).");
                            return _cached;
                        }
                    }
                }
            }
            finally
            {
                try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            }

            _cached = new HardwareEncoderProbeResult(null, "No working hardware H.264 encoder found; using libx264 ultrafast+fastdecode.");
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static IReadOnlyList<string> BuildProbeTestArgsForEncoder(string encoderName, string outputPath)
    {
        var all = GetCandidatesForOs(isWindows: true)
            .Concat(GetCandidatesForOs(isWindows: false, isMac: false))
            .Concat(GetCandidatesForOs(isWindows: false, isMac: true));
        var match = all.FirstOrDefault(c => c.EncoderName.Equals(encoderName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown hardware encoder '{encoderName}'.", nameof(encoderName));
        return BuildProbeTestArgs(match, outputPath);
    }

    private static List<string> BuildProbeTestArgs(Candidate c, string outputPath)
    {
        var args = new List<string>
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats"
        };
        args.AddRange(c.TestInputPreArgs);
        args.AddRange([
            "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30:d=1",
            "-vf", c.TestFilter
        ]);
        args.AddRange(c.ProxyEncoderArgs);
        args.AddRange(["-y", outputPath]);
        return args;
    }

    private sealed record Candidate(
        string EncoderName,
        string[] ProxyInputPreArgs,
        string[] TestInputPreArgs,
        string[] ProxyFilterPrefixArgs,
        string[] ProxyEncoderArgs,
        string[] ExportEncoderArgs,
        string TestFilter);

    private static List<Candidate> GetPlatformCandidates() =>
        GetCandidatesForOs(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    private static List<Candidate> GetCandidatesForOs(bool isWindows, bool isMac = false)
    {
        var list = new List<Candidate>();
        if (isMac)
        {
            list.Add(new Candidate(
                "h264_videotoolbox",
                ["-hwaccel", "auto"],
                [],
                [],
                ["-c:v", "h264_videotoolbox", "-q:v", "55"],
                ["-c:v", "h264_videotoolbox", "-q:v", "55"],
                "format=yuv420p"));
            return list;
        }

        if (isWindows)
        {
            list.Add(new Candidate(
                "h264_nvenc",
                ["-hwaccel", "auto"],
                [],
                [],
                ["-c:v", "h264_nvenc", "-preset", "p2", "-rc", "vbr", "-cq", "23", "-b:v", "0"],
                ["-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "21", "-b:v", "0"],
                "format=yuv420p"));
            list.Add(new Candidate(
                "h264_qsv",
                ["-hwaccel", "auto"],
                [],
                [],
                ["-c:v", "h264_qsv", "-global_quality", "23", "-preset", "veryfast"],
                ["-c:v", "h264_qsv", "-global_quality", "21", "-preset", "medium"],
                "format=nv12"));
            list.Add(new Candidate(
                "h264_amf",
                ["-hwaccel", "auto"],
                [],
                [],
                ["-c:v", "h264_amf", "-quality", "speed"],
                ["-c:v", "h264_amf", "-quality", "balanced"],
                "format=yuv420p"));
        }
        else
        {
            list.Add(new Candidate(
                "h264_nvenc",
                ["-hwaccel", "auto"],
                [],
                [],
                ["-c:v", "h264_nvenc", "-preset", "p2", "-rc", "vbr", "-cq", "23", "-b:v", "0"],
                ["-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "21", "-b:v", "0"],
                "format=yuv420p"));
            list.Add(new Candidate(
                "h264_vaapi",
                ["-vaapi_device", "/dev/dri/renderD128"],
                ["-vaapi_device", "/dev/dri/renderD128"],
                ["format=nv12,hwupload"],
                ["-c:v", "h264_vaapi", "-qp", "23"],
                ["-c:v", "h264_vaapi", "-qp", "21"],
                "format=nv12,hwupload"));
        }

        return list;
    }
}
