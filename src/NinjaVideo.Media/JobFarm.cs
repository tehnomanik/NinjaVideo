namespace NinjaVideo.Media;

public enum JobPriority
{
    UserVisible = 0,
    Import = 1,
    Background = 2
}

public enum JobLane
{
    Transcode,
    Light
}

public sealed record JobExecutionContext(
    int Attempt,
    Action<int> ReportProgress,
    CancellationToken CancellationToken);

public sealed record JobRecord(
    Guid JobId,
    Guid AssetId,
    string Kind,
    JobLane Lane,
    bool Succeeded,
    bool UsedHardware,
    string? EncoderName,
    string? ErrorTail,
    TimeSpan Elapsed);

public sealed class MediaJob
{
    public Guid JobId { get; } = Guid.NewGuid();
    public required Guid AssetId { get; init; }
    public required string Kind { get; init; }
    public required JobLane Lane { get; init; }
    public required JobPriority Priority { get; init; }
    public Func<int>? DynamicOrder { get; init; }
    public required Func<JobExecutionContext, Task<JobOutcome>> RunAsync { get; init; }
    public Action<int>? OnProgress { get; init; }
    public Action<JobRecord>? OnCompleted { get; init; }
}

public sealed record JobOutcome(
    bool Succeeded,
    bool UsedHardware = false,
    string? EncoderName = null,
    string? ErrorTail = null);

/// <summary>
/// Priority job farm with separate concurrency caps for transcodes (<=2, 1 on <6 cores) and light jobs (<=2),
/// retry-once fault tolerance, cancellation (process kill), and dynamic ordering support.
/// </summary>
public sealed class JobFarm : IDisposable
{
    private readonly int _maxTranscodes;
    private readonly int _maxLightJobs;
    private readonly object _lock = new();
    private readonly List<QueuedJob> _queue = new();
    private readonly Dictionary<Guid, QueuedJob> _runningByJob = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private int _activeTranscodes;
    private int _activeLight;
    private long _nextSeq;
    private bool _disposed;

    public JobFarm(int? maxTranscodes = null, int? maxLightJobs = null)
    {
        _maxTranscodes = Math.Max(1, maxTranscodes ?? (Environment.ProcessorCount < 6 ? 1 : 2));
        _maxLightJobs = Math.Max(1, maxLightJobs ?? 2);
    }

    public int MaxTranscodes => _maxTranscodes;
    public int MaxLightJobs => _maxLightJobs;

    public int PendingCount
    {
        get { lock (_lock) return _queue.Count; }
    }

    public int ActiveCount
    {
        get { lock (_lock) return _runningByJob.Count; }
    }

    public event Action<JobRecord>? JobCompleted;

    public Guid Enqueue(MediaJob job)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var q = new QueuedJob(job, Interlocked.Increment(ref _nextSeq), _disposeCts.Token);
        lock (_lock)
        {
            _queue.Add(q);
        }
        PumpQueue();
        return job.JobId;
    }

    public void CancelAsset(Guid assetId)
    {
        List<QueuedJob> toCancel = new();
        lock (_lock)
        {
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                if (_queue[i].Job.AssetId == assetId)
                {
                    toCancel.Add(_queue[i]);
                    _queue.RemoveAt(i);
                }
            }
            foreach (var r in _runningByJob.Values)
            {
                if (r.Job.AssetId == assetId)
                    toCancel.Add(r);
            }
        }

        foreach (var item in toCancel)
        {
            item.Cts.Cancel();
        }
    }

    public void CancelAll()
    {
        List<QueuedJob> toCancel;
        lock (_lock)
        {
            toCancel = new List<QueuedJob>(_queue.Count + _runningByJob.Count);
            toCancel.AddRange(_queue);
            _queue.Clear();
            toCancel.AddRange(_runningByJob.Values);
        }
        foreach (var item in toCancel)
            item.Cts.Cancel();
    }

    private void PumpQueue()
    {
        List<QueuedJob>? toStart = null;

        lock (_lock)
        {
            if (_disposed) return;

            while (true)
            {
                QueuedJob? next = PickNextEligibleLocked();
                if (next is null) break;

                _queue.Remove(next);
                if (next.Job.Lane == JobLane.Transcode)
                    _activeTranscodes++;
                else
                    _activeLight++;

                _runningByJob[next.Job.JobId] = next;
                toStart ??= new List<QueuedJob>();
                toStart.Add(next);
            }
        }

        if (toStart is null) return;
        foreach (var item in toStart)
        {
            _ = Task.Run(() => ExecuteWithRetryAsync(item));
        }
    }

    private QueuedJob? PickNextEligibleLocked()
    {
        bool canTranscode = _activeTranscodes < _maxTranscodes;
        bool canLight = _activeLight < _maxLightJobs;
        if (!canTranscode && !canLight) return null;

        QueuedJob? best = null;
        foreach (var q in _queue)
        {
            if (q.Job.Lane == JobLane.Transcode && !canTranscode) continue;
            if (q.Job.Lane == JobLane.Light && !canLight) continue;
            if (q.Cts.IsCancellationRequested) continue;

            if (best is null || ComparePriority(q, best) < 0)
            {
                best = q;
            }
        }
        return best;
    }

    private static int ComparePriority(QueuedJob a, QueuedJob b)
    {
        int p = a.Job.Priority.CompareTo(b.Job.Priority);
        if (p != 0) return p;

        int dynA = a.Job.DynamicOrder?.Invoke() ?? 0;
        int dynB = b.Job.DynamicOrder?.Invoke() ?? 0;
        int d = dynA.CompareTo(dynB);
        if (d != 0) return d;

        return a.Sequence.CompareTo(b.Sequence);
    }

    private async Task ExecuteWithRetryAsync(QueuedJob item)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        JobOutcome outcome = new(false, ErrorTail: "Cancelled");

        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (item.Cts.IsCancellationRequested)
                {
                    outcome = new JobOutcome(false, ErrorTail: "Cancelled");
                    break;
                }

                try
                {
                    var ctx = new JobExecutionContext(
                        attempt,
                        pct => item.Job.OnProgress?.Invoke(Math.Clamp(pct, 0, 100)),
                        item.Cts.Token);

                    outcome = await item.Job.RunAsync(ctx).ConfigureAwait(false);
                    if (outcome.Succeeded)
                        break;
                }
                catch (OperationCanceledException)
                {
                    outcome = new JobOutcome(false, ErrorTail: "Cancelled");
                    break;
                }
                catch (Exception ex)
                {
                    outcome = new JobOutcome(false, ErrorTail: ex.Message);
                }
            }
        }
        finally
        {
            sw.Stop();
            lock (_lock)
            {
                _runningByJob.Remove(item.Job.JobId);
                if (item.Job.Lane == JobLane.Transcode)
                    _activeTranscodes = Math.Max(0, _activeTranscodes - 1);
                else
                    _activeLight = Math.Max(0, _activeLight - 1);
            }

            var record = new JobRecord(
                item.Job.JobId,
                item.Job.AssetId,
                item.Job.Kind,
                item.Job.Lane,
                outcome.Succeeded,
                outcome.UsedHardware,
                outcome.EncoderName,
                outcome.ErrorTail,
                sw.Elapsed);

            try { item.Job.OnCompleted?.Invoke(record); } catch { }
            try { JobCompleted?.Invoke(record); } catch { }
            item.Cts.Dispose();

            PumpQueue();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAll();
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private sealed class QueuedJob
    {
        public MediaJob Job { get; }
        public long Sequence { get; }
        public CancellationTokenSource Cts { get; }

        public QueuedJob(MediaJob job, long sequence, CancellationToken parentToken)
        {
            Job = job;
            Sequence = sequence;
            Cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        }
    }
}
