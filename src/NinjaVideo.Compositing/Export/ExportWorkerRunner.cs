using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NinjaVideo.Core;
using NinjaVideo.Media;
using SkiaSharp;

namespace NinjaVideo.Compositing;

/// <summary>
/// Headless export worker entrypoint running isolated in a child process (--export-worker &lt;specJson&gt;).
/// Renders offline audio WAV via OfflineAudioRenderer, composites exact original-resolution BGRA frames via Compositor + ExportResolver,
/// streams rawvideo into ffmpeg stdin with concurrent stdout/stderr drains, and emits JSON-line IPC events to stdout.
/// </summary>
public static class ExportWorkerRunner
{
    public static async Task<int> RunFromArgsAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
        {
            Console.Error.WriteLine("Usage: --export-worker <specJsonPath>");
            return 2;
        }

        string specPath = Path.GetFullPath(args[1]);
        if (!File.Exists(specPath))
        {
            EmitIpc(new ExportIpcEvent("failed", ErrorMessage: $"Export job spec file not found: '{specPath}'."));
            return 2;
        }

        ExportJobSpec spec;
        try
        {
            spec = ExportJobSpec.FromJson(await File.ReadAllTextAsync(specPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            EmitIpc(new ExportIpcEvent("failed", ErrorMessage: $"Invalid export spec: {ex.Message}"));
            return 2;
        }

        return await ExecuteAsync(spec, EmitIpc, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<int> ExecuteAsync(
        ExportJobSpec spec,
        Action<ExportIpcEvent>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        var paths = new AppDataPaths(spec.AppDataRoot);
        paths.EnsureDirectoriesExist();
        var cachePaths = new MediaCachePaths(paths);

        string tempWavPath = string.Empty;
        string tempMp4Path = string.Empty;

        var rangeStart = TimeCode.Clamp(spec.RangeStart ?? TimeCode.Zero, TimeCode.Zero, spec.Document.TotalDuration);
        var rangeEnd = TimeCode.Clamp(spec.RangeEnd ?? spec.Document.TotalDuration, rangeStart, spec.Document.TotalDuration);
        var exportDuration = TimeCode.Max(TimeCode.Zero, rangeEnd - rangeStart);
        long totalFrames = Math.Max(1L, exportDuration.TotalFrames(spec.Preset.Fps));
        var sw = Stopwatch.StartNew();
        var stderrRing = new Queue<string>(32);
        var stderrLock = new object();
        Process? ffmpegProc = null;

        try
        {
            var binaries = FfmpegLocator.Resolve();
            var snap = new TimelineSnapshot(1, spec.Document);

            // 1. Pre-flight space & destination check on destination volume; place temp WAV/MP4 beside destination for atomic rename
            long neededBytes = ExportFfmpegBuilder.EstimateRequiredBytes(spec.Document, spec.Preset, exportDuration.Seconds);
            var (ok, destErr) = ExportFfmpegBuilder.ValidateDestinationAndSpace(spec.DestinationPath, neededBytes);
            if (!ok)
                throw new IOException(destErr ?? "Destination validation failed.");

            (tempWavPath, tempMp4Path) = ExportFfmpegBuilder.GetTempExportPaths(spec.DestinationPath, spec.JobId);

            // 2. Render offline audio mix to temporary WAV first (ffmpeg opens WAV as input 1 on spawn)
            await OfflineAudioRenderer.RenderToWavAsync(
                snap,
                totalFrames,
                spec.Preset.Fps,
                cachePaths,
                binaries.FfmpegPath,
                tempWavPath,
                cancellationToken,
                rangeStart.Seconds).ConfigureAwait(false);

            // 3. Spawn ffmpeg consuming BGRA rawvideo on stdin + WAV input 1
            var ffArgs = ExportFfmpegBuilder.BuildArgs(spec.Preset, tempWavPath, tempMp4Path);
            var psi = new ProcessStartInfo
            {
                FileName = binaries.FfmpegPath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in ffArgs)
                psi.ArgumentList.Add(a);

            ffmpegProc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start ffmpeg export process.");

            long encodedFrameProgress = 0;
            double reportedFps = 0.0;

            // Dedicated concurrent stdout (-progress pipe:1) & stderr drain tasks to prevent 64KB pipe buffer deadlock
            var stdoutTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await ffmpegProc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (line.StartsWith("frame=", StringComparison.OrdinalIgnoreCase))
                    {
                        if (long.TryParse(line["frame=".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long f))
                            Interlocked.Exchange(ref encodedFrameProgress, f);
                    }
                    else if (line.StartsWith("fps=", StringComparison.OrdinalIgnoreCase))
                    {
                        if (double.TryParse(line["fps=".Length..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fps))
                            Volatile.Write(ref reportedFps, fps);
                    }
                    else if (line.StartsWith("progress=continue", StringComparison.OrdinalIgnoreCase))
                    {
                        long curFrame = Interlocked.Read(ref encodedFrameProgress);
                        double elapsed = sw.Elapsed.TotalSeconds;
                        double effFps = Volatile.Read(ref reportedFps);
                        if (effFps <= 0.01 && elapsed > 0.05)
                            effFps = curFrame / elapsed;
                        double eta = effFps > 0.01 ? Math.Max(0.0, (totalFrames - curFrame) / effFps) : 0.0;
                        onEvent?.Invoke(new ExportIpcEvent("progress", curFrame, totalFrames, effFps, eta, elapsed));
                    }
                }
            }, CancellationToken.None);

            var stderrTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await ffmpegProc.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    lock (stderrLock)
                    {
                        if (stderrRing.Count >= 32)
                            stderrRing.Dequeue();
                        stderrRing.Enqueue(line);
                    }
                }
            }, CancellationToken.None);

            // 4. Composite and stream exact BGRA frames in strict timeline order
            int width = spec.Preset.Width;
            int height = spec.Preset.Height;
            int rowBytes = width * 4;
            byte[] frameBuffer = new byte[rowBytes * height];
            var frameHashes = spec.RecordFrameHashes ? new List<string>((int)Math.Min(totalFrames, 50_000)) : null;

            using var pool = new GlobalFramePool(budgetBytes: width >= 3840 ? 768L * 1024 * 1024 : 384L * 1024 * 1024);
            using var resolver = new ExportResolver(pool);
            using var compositor = new Compositor();
            using var target = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);

            var stdinStream = ffmpegProc.StandardInput.BaseStream;
            long lastEmitTick = Environment.TickCount64;

            for (long n = 0; n < totalFrames; n++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var t = rangeStart + TimeCode.FromFrames(n, spec.Preset.Fps);
                compositor.Render(snap, t, target, resolver);
                resolver.RetireCompletedStreams(spec.Document, t);

                CopyBitmapBgraContiguous(target, frameBuffer, rowBytes, height);

                if (frameHashes is not null)
                    frameHashes.Add(ProjectSerializer.ComputeSha256Hex(frameBuffer));

                stdinStream.Write(frameBuffer, 0, frameBuffer.Length);

                long nowTick = Environment.TickCount64;
                if (nowTick - lastEmitTick >= 250)
                {
                    lastEmitTick = nowTick;
                    long curF = Math.Max(n + 1, Interlocked.Read(ref encodedFrameProgress));
                    curF = Math.Min(totalFrames, curF);
                    double elapsed = sw.Elapsed.TotalSeconds;
                    double fpsEst = elapsed > 0.05 ? curF / elapsed : 0.0;
                    double eta = fpsEst > 0.01 ? Math.Max(0.0, (totalFrames - curF) / fpsEst) : 0.0;
                    onEvent?.Invoke(new ExportIpcEvent("progress", curF, totalFrames, fpsEst, eta, elapsed));
                }
            }

            stdinStream.Flush();
            stdinStream.Close();

            await ffmpegProc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

            string stderrTail = BuildStderrTail(stderrRing, stderrLock);
            if (ffmpegProc.ExitCode != 0 || !File.Exists(tempMp4Path) || new FileInfo(tempMp4Path).Length < 512)
                throw new InvalidDataException($"ffmpeg export failed (exit {ffmpegProc.ExitCode}): {stderrTail}");

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(spec.DestinationPath))!);
            File.Move(tempMp4Path, spec.DestinationPath, overwrite: true);

            if (frameHashes is not null && !string.IsNullOrWhiteSpace(spec.OutputHashesPath))
            {
                string hashText = string.Join("\n", frameHashes) + "\n";
                AtomicFile.WriteAllTextAtomic(spec.OutputHashesPath, hashText);
            }

            double finalElapsed = sw.Elapsed.TotalSeconds;
            double finalFps = finalElapsed > 0.001 ? totalFrames / finalElapsed : totalFrames;
            onEvent?.Invoke(new ExportIpcEvent(
                "completed",
                Frame: totalFrames,
                TotalFrames: totalFrames,
                EncodeFps: finalFps,
                EtaSeconds: 0.0,
                ElapsedSeconds: finalElapsed,
                OutputPath: spec.DestinationPath));

            return 0;
        }
        catch (OperationCanceledException)
        {
            TryKillTree(ffmpegProc);
            onEvent?.Invoke(new ExportIpcEvent("failed", ErrorMessage: "Export cancelled."));
            return 1;
        }
        catch (Exception ex)
        {
            TryKillTree(ffmpegProc);
            string stderrTail = BuildStderrTail(stderrRing, stderrLock);
            onEvent?.Invoke(new ExportIpcEvent(
                "failed",
                ElapsedSeconds: sw.Elapsed.TotalSeconds,
                ErrorMessage: ex.Message,
                StderrTail: stderrTail));
            return 1;
        }
        finally
        {
            TryDelete(tempWavPath);
            TryDelete(tempMp4Path);
            ffmpegProc?.Dispose();
        }
    }

    private static unsafe void CopyBitmapBgraContiguous(SKBitmap bmp, byte[] dst, int rowBytes, int height)
    {
        byte* srcPtr = (byte*)bmp.GetPixels();
        int srcStride = bmp.RowBytes;
        fixed (byte* dstPtr = dst)
        {
            if (srcStride == rowBytes)
            {
                Buffer.MemoryCopy(srcPtr, dstPtr, dst.Length, dst.Length);
                return;
            }
            for (int y = 0; y < height; y++)
            {
                Buffer.MemoryCopy(srcPtr + y * srcStride, dstPtr + y * rowBytes, rowBytes, rowBytes);
            }
        }
    }

    private static string BuildStderrTail(Queue<string> ring, object gate)
    {
        lock (gate)
        {
            return ring.Count == 0 ? string.Empty : string.Join(" | ", ring);
        }
    }

    private static void TryKillTree(Process? p)
    {
        if (p is null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void EmitIpc(ExportIpcEvent ev)
    {
        Console.Out.WriteLine(ev.ToJsonLine());
        Console.Out.Flush();
    }
}
