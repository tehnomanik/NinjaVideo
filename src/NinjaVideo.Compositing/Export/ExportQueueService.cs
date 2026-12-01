using System.Diagnostics;
using System.Text;
using NinjaVideo.Core;

namespace NinjaVideo.Compositing;

/// <summary>
/// Manages queued out-of-process exports (one active at a time), relaying IPC progress,
/// single automatic retry on worker failure, and fast process-tree cancellation (&lt; 200 ms).
/// </summary>
public sealed class ExportQueueService : IDisposable
{
    private readonly string? _workerExecutableOverride;
    private readonly object _lock = new();
    private readonly Queue<(ExportJobSpec Spec, int MaxRetries)> _queue = new();
    private bool _running;
    private bool _disposed;
    private Process? _activeProcess;
    private CancellationTokenSource? _activeCts;
    private Guid? _activeJobId;

    public ExportQueueService(string? workerExecutableOverride = null)
    {
        _workerExecutableOverride = workerExecutableOverride;
    }

    public event Action<ExportProgressState>? ProgressUpdated;
    public event Action<ExportProgressState>? ExportFinished;

    public bool IsExporting { get { lock (_lock) return _activeJobId.HasValue; } }
    public int QueuedCount { get { lock (_lock) return _queue.Count; } }

    public Task<ExportProgressState> EnqueueAsync(ExportJobSpec spec, int maxRetries = 1)
    {
        var tcs = new TaskCompletionSource<ExportProgressState>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDone(ExportProgressState s)
        {
            if (s.JobId != spec.JobId) return;
            ExportFinished -= OnDone;
            tcs.TrySetResult(s);
        }
        ExportFinished += OnDone;

        lock (_lock)
        {
            if (_disposed)
            {
                ExportFinished -= OnDone;
                tcs.TrySetCanceled();
                return tcs.Task;
            }
            _queue.Enqueue((spec, Math.Max(0, maxRetries)));
            if (!_running)
            {
                _running = true;
                _ = Task.Run(ProcessQueueAsync);
            }
        }
        return tcs.Task;
    }

    public void CancelCurrent()
    {
        Process? proc;
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _activeCts;
            proc = _activeProcess;
        }
        try { cts?.Cancel(); } catch { }
        try { if (proc is not null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
    }

    private async Task ProcessQueueAsync()
    {
        while (true)
        {
            (ExportJobSpec Spec, int MaxRetries) item;
            lock (_lock)
            {
                if (_disposed || _queue.Count == 0)
                {
                    _running = false;
                    _activeJobId = null;
                    return;
                }
                item = _queue.Dequeue();
                _activeJobId = item.Spec.JobId;
            }

            var finalState = await RunWithRetriesAsync(item.Spec, item.MaxRetries).ConfigureAwait(false);
            ExportFinished?.Invoke(finalState);
        }
    }

    private async Task<ExportProgressState> RunWithRetriesAsync(ExportJobSpec spec, int maxRetries)
    {
        var rStart = TimeCode.Clamp(spec.RangeStart ?? TimeCode.Zero, TimeCode.Zero, spec.Document.TotalDuration);
        var rEnd = TimeCode.Clamp(spec.RangeEnd ?? spec.Document.TotalDuration, rStart, spec.Document.TotalDuration);
        long estTotalFrames = Math.Max(1L, TimeCode.Max(TimeCode.Zero, rEnd - rStart).TotalFrames(spec.Preset.Fps));
        var lastState = new ExportProgressState(
            spec.JobId,
            spec.DestinationPath,
            spec.Preset.DisplayName,
            0,
            estTotalFrames,
            0,
            0,
            0);

        ProgressUpdated?.Invoke(lastState);

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            using var cts = new CancellationTokenSource();
            lock (_lock)
            {
                if (_disposed)
                    return lastState with { IsCancelled = true, ErrorMessage = "Export cancelled." };
                _activeCts = cts;
            }

            var result = await RunWorkerOnceAsync(spec, estTotalFrames, state =>
            {
                lastState = state;
                ProgressUpdated?.Invoke(state);
            }, cts.Token).ConfigureAwait(false);

            lock (_lock)
            {
                _activeCts = null;
                _activeProcess = null;
            }

            if (result.IsCompleted || result.IsCancelled || attempt >= maxRetries)
                return result;

            lastState = result;
        }

        return lastState;
    }

    private async Task<ExportProgressState> RunWorkerOnceAsync(
        ExportJobSpec spec,
        long estTotalFrames,
        Action<ExportProgressState> onProgress,
        CancellationToken cancellationToken)
    {
        var paths = new AppDataPaths(spec.AppDataRoot);
        string tmpDir = Path.Combine(paths.CacheDir, "tmp");
        Directory.CreateDirectory(tmpDir);
        string specPath = Path.Combine(tmpDir, $"export-spec-{spec.JobId:N}.json");
        await File.WriteAllTextAsync(specPath, spec.ToJson(), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        Process? proc = null;
        var currentState = new ExportProgressState(spec.JobId, spec.DestinationPath, spec.Preset.DisplayName, 0, estTotalFrames, 0, 0, 0);

        try
        {
            var psi = CreateWorkerStartInfo(specPath);
            proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start headless export worker process.");

            lock (_lock)
            {
                _activeProcess = proc;
            }

            ExportIpcEvent? terminalEvent = null;
            var stderrLines = new Queue<string>(16);

            var outTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    var ev = ExportIpcEvent.TryParse(line);
                    if (ev is null) continue;

                    if (ev.Kind == "progress")
                    {
                        currentState = currentState with
                        {
                            Frame = ev.Frame,
                            TotalFrames = ev.TotalFrames > 0 ? ev.TotalFrames : estTotalFrames,
                            EncodeFps = ev.EncodeFps,
                            EtaSeconds = ev.EtaSeconds,
                            ElapsedSeconds = ev.ElapsedSeconds
                        };
                        onProgress(currentState);
                    }
                    else if (ev.Kind is "completed" or "failed")
                    {
                        terminalEvent = ev;
                    }
                }
            }, CancellationToken.None);

            var errTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    lock (stderrLines)
                    {
                        if (stderrLines.Count >= 16)
                            stderrLines.Dequeue();
                        stderrLines.Enqueue(line);
                    }
                }
            }, CancellationToken.None);

            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(outTask, errTask).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                return currentState with
                {
                    IsCancelled = true,
                    ElapsedSeconds = sw.Elapsed.TotalSeconds,
                    ErrorMessage = "Export cancelled."
                };
            }

            if (proc.ExitCode == 0 && terminalEvent?.Kind == "completed" && File.Exists(spec.DestinationPath))
            {
                return currentState with
                {
                    Frame = terminalEvent.TotalFrames > 0 ? terminalEvent.TotalFrames : estTotalFrames,
                    TotalFrames = terminalEvent.TotalFrames > 0 ? terminalEvent.TotalFrames : estTotalFrames,
                    EncodeFps = terminalEvent.EncodeFps,
                    EtaSeconds = 0.0,
                    ElapsedSeconds = terminalEvent.ElapsedSeconds > 0 ? terminalEvent.ElapsedSeconds : sw.Elapsed.TotalSeconds,
                    IsCompleted = true
                };
            }

            string workerStderr;
            lock (stderrLines)
                workerStderr = stderrLines.Count > 0 ? string.Join(" | ", stderrLines) : string.Empty;

            string errMsg = !string.IsNullOrWhiteSpace(terminalEvent?.ErrorMessage)
                ? terminalEvent.ErrorMessage
                : $"Export worker exited with code {proc.ExitCode}.";
            string? errTail = !string.IsNullOrWhiteSpace(terminalEvent?.StderrTail)
                ? terminalEvent.StderrTail
                : (string.IsNullOrWhiteSpace(workerStderr) ? null : workerStderr);

            return currentState with
            {
                IsFailed = true,
                ElapsedSeconds = sw.Elapsed.TotalSeconds,
                ErrorMessage = errMsg,
                StderrTail = errTail
            };
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(proc);
            return currentState with
            {
                IsCancelled = true,
                ElapsedSeconds = sw.Elapsed.TotalSeconds,
                ErrorMessage = "Export cancelled."
            };
        }
        catch (Exception ex)
        {
            TryKillProcessTree(proc);
            return currentState with
            {
                IsFailed = true,
                ElapsedSeconds = sw.Elapsed.TotalSeconds,
                ErrorMessage = ex.Message
            };
        }
        finally
        {
            proc?.Dispose();
            TryDeleteWithRetry(specPath);
            try
            {
                var (tempWavPath, tempMp4Path) = ExportFfmpegBuilder.GetTempExportPaths(spec.DestinationPath, spec.JobId);
                TryDeleteWithRetry(tempWavPath);
                TryDeleteWithRetry(tempMp4Path);
            }
            catch { }
        }
    }

    private static void TryKillProcessTree(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(500);
            }
        }
        catch { }
    }

    private static void TryDeleteWithRetry(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < 7)
            {
                Thread.Sleep(35);
            }
            catch (UnauthorizedAccessException) when (attempt < 7)
            {
                Thread.Sleep(35);
            }
            catch
            {
                return;
            }
        }
    }

    private ProcessStartInfo CreateWorkerStartInfo(string specPath)
    {
        string exe = !string.IsNullOrWhiteSpace(_workerExecutableOverride)
            ? _workerExecutableOverride
            : ResolveDefaultWorkerExecutable();

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string appDll = Path.Combine(AppContext.BaseDirectory, "NinjaVideo.App.dll");
            if (!File.Exists(appDll))
                throw new FileNotFoundException("Cannot locate NinjaVideo.App.dll for export worker.", appDll);
            psi.ArgumentList.Add("exec");
            psi.ArgumentList.Add(appDll);
        }

        psi.ArgumentList.Add("--export-worker");
        psi.ArgumentList.Add(specPath);
        return psi;
    }

    private static string ResolveDefaultWorkerExecutable()
    {
        string? cur = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(cur) &&
            !Path.GetFileNameWithoutExtension(cur).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileNameWithoutExtension(cur).Contains("testhost", StringComparison.OrdinalIgnoreCase))
        {
            return cur;
        }

        string bundledExe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "NinjaVideo.App.exe" : "NinjaVideo.App");
        if (File.Exists(bundledExe))
            return bundledExe;

        return cur ?? "dotnet";
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _queue.Clear();
        }
        CancelCurrent();
    }
}
