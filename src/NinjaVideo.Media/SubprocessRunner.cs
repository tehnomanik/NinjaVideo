using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace NinjaVideo.Media;

public readonly record struct FfmpegProgress(
    long Frame,
    long OutTimeUs,
    double Speed,
    long TotalSizeBytes,
    bool IsEnd);

public sealed record SubprocessResult(
    int ExitCode,
    string Stdout,
    string StderrTail,
    bool TimedOut,
    bool Cancelled,
    TimeSpan Elapsed);

/// <summary>
/// Executes child processes with concurrent stdout/stderr draining, 2 KB stderr tail capture,
/// -progress pipe:1 parsing, cancellation (kill tree <= 200 ms), and watchdog timeouts.
/// </summary>
public static class SubprocessRunner
{
    public const int MaxStderrTailBytes = 2048;

    public static async Task<SubprocessResult> RunAsync(
        string executable,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        Action<FfmpegProgress>? onProgress = null,
        Func<Stream, CancellationToken, Task>? stdoutStreamReader = null)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
            StandardOutputEncoding = stdoutStreamReader is null ? Encoding.UTF8 : null,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        var sw = Stopwatch.StartNew();
        if (!proc.Start())
            throw new InvalidOperationException($"Failed to start process '{executable}'.");

        using var timeoutCts = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var stderrTail = new CircularTextTail(MaxStderrTailBytes);
        string stdoutText = string.Empty;

        Task stderrTask = DrainStderrAsync(proc.StandardError, stderrTail);
        Task stdoutTask = stdoutStreamReader is not null
            ? stdoutStreamReader(proc.StandardOutput.BaseStream, linkedCts.Token)
            : DrainStdoutAsync(proc.StandardOutput, onProgress, s => stdoutText = s);

        using var cancelReg = linkedCts.Token.Register(() => TryKillTree(proc));

        bool timedOut = false;
        bool cancelled = false;

        try
        {
            await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            timedOut = timeout.HasValue && timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            cancelled = cancellationToken.IsCancellationRequested;
        }

        try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { }

        sw.Stop();
        int exitCode = proc.HasExited ? proc.ExitCode : -1;
        return new SubprocessResult(exitCode, stdoutText, stderrTail.ToString(), timedOut, cancelled, sw.Elapsed);
    }

    private static async Task DrainStderrAsync(StreamReader reader, CircularTextTail tail)
    {
        char[] buf = new char[1024];
        while (true)
        {
            int n = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
            if (n <= 0) break;
            tail.Append(buf.AsSpan(0, n));
        }
    }

    private static async Task DrainStdoutAsync(
        StreamReader reader,
        Action<FfmpegProgress>? onProgress,
        Action<string> setStdout)
    {
        if (onProgress is null)
        {
            string all = await reader.ReadToEndAsync().ConfigureAwait(false);
            setStdout(all);
            return;
        }

        var sb = new StringBuilder();
        long frame = 0;
        long outTimeUs = 0;
        double speed = 0;
        long totalSize = 0;

        while (true)
        {
            string? line = await reader.ReadLineAsync().ConfigureAwait(false);
            if (line is null) break;
            sb.AppendLine(line);

            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();

            switch (key)
            {
                case "frame":
                    long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out frame);
                    break;
                case "out_time_us":
                    // FFmpeg -progress also emits "out_time_ms" which is actually in microseconds; prefer out_time_us.
                    if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us))
                        outTimeUs = us;
                    break;
                case "total_size":
                    long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out totalSize);
                    break;
                case "speed":
                    string num = val.EndsWith('x') ? val[..^1] : val;
                    double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out speed);
                    break;
                case "progress":
                    bool isEnd = string.Equals(val, "end", StringComparison.OrdinalIgnoreCase);
                    onProgress(new FfmpegProgress(frame, outTimeUs, speed, totalSize, isEnd));
                    break;
            }
        }

        setStdout(sb.ToString());
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    private sealed class CircularTextTail
    {
        private readonly int _maxChars;
        private readonly StringBuilder _sb = new();

        public CircularTextTail(int maxChars) => _maxChars = maxChars;

        public void Append(ReadOnlySpan<char> span)
        {
            _sb.Append(span);
            if (_sb.Length > _maxChars * 2)
            {
                _sb.Remove(0, _sb.Length - _maxChars);
            }
        }

        public override string ToString()
        {
            if (_sb.Length <= _maxChars) return _sb.ToString().Trim();
            return _sb.ToString(_sb.Length - _maxChars, _maxChars).Trim();
        }
    }
}
