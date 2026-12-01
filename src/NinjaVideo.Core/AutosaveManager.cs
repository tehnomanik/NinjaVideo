namespace NinjaVideo.Core;

/// <summary>
/// Periodic rotating autosave (project.autosave-1..5.nvp) reading lock-free from CommandStack.PublishedSnapshot.
/// </summary>
public sealed class AutosaveManager : IDisposable
{
    public const int MaxAutosaveSlots = 5;
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30);

    private readonly CommandStack _stack;
    private readonly PeriodicTimer _timer;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loopTask;

    private string? _projectPath;
    private long _lastSavedSnapshotVersion;
    private int _nextSlot = 1;
    private bool _disposed;

    public AutosaveManager(CommandStack stack, TimeSpan? interval = null)
    {
        _stack = stack;
        _lastSavedSnapshotVersion = stack.PublishedSnapshot.Version;
        _timer = new PeriodicTimer(interval ?? DefaultInterval);
        _loopTask = Task.Run(RunLoopAsync);
    }

    public string? ProjectPath
    {
        get => Volatile.Read(ref _projectPath);
        set => Volatile.Write(ref _projectPath, value);
    }

    public event Action<string>? Autosaved;
    public event Action<Exception>? AutosaveFailed;

    public void MarkClean(long snapshotVersion)
    {
        Interlocked.Exchange(ref _lastSavedSnapshotVersion, snapshotVersion);
    }

    public bool TryAutosaveNow(out string? savedPath)
    {
        savedPath = null;
        string? projectPath = ProjectPath;
        if (string.IsNullOrWhiteSpace(projectPath))
            return false;

        var snap = _stack.PublishedSnapshot;
        long lastVer = Interlocked.Read(ref _lastSavedSnapshotVersion);
        if (snap.Version <= lastVer)
            return false;

        savedPath = WriteRotatingAutosave(projectPath, snap.Document);
        Interlocked.Exchange(ref _lastSavedSnapshotVersion, snap.Version);
        Autosaved?.Invoke(savedPath);
        return true;
    }

    public string WriteRotatingAutosave(string projectPath, TimelineDocument doc)
    {
        string full = Path.GetFullPath(projectPath);
        string dir = Path.GetDirectoryName(full) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(full);

        int slot = _nextSlot;
        _nextSlot = (_nextSlot % MaxAutosaveSlots) + 1;

        string slotPath = Path.Combine(dir, $"{stem}.autosave-{slot}.nvp");
        byte[] bytes = ProjectSerializer.SerializeToUtf8Bytes(doc);
        AtomicFile.WriteAllBytesAtomic(slotPath, bytes);
        return slotPath;
    }

    private async Task RunLoopAsync()
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                try
                {
                    TryAutosaveNow(out _);
                }
                catch (Exception ex)
                {
                    AutosaveFailed?.Invoke(ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _timer.Dispose();
        try { _loopTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _cts.Dispose();
    }
}
