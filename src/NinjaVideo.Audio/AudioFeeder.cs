using NinjaVideo.Core;

namespace NinjaVideo.Audio;

internal enum FeederCmdKind
{
    Play,
    Pause,
    Seek
}

internal struct FeederCmd
{
    public FeederCmdKind Kind;
    public long TargetFrame;
}

/// <summary>
/// Alloc-disciplined soft real-time audio feeder thread.
/// Mixes 150 ms ahead into the active SPSC ring, handles standby-ring swaps with reuse handshake
/// and 5 ms micro-crossfade on snapshot edits, and processes seek/play/pause via a lock-free SPSC mailbox.
/// </summary>
public sealed class AudioFeeder : IDisposable
{
    public const int TargetLeadFrames = 7200;       // 150 ms @ 48 kHz
    public const int SwapOffsetFrames = 1920;       // 40 ms ahead switch point
    public const int MicroCrossfadeFrames = 240;    // 5 ms seam crossfade
    public const int MixChunkFrames = AudioMixer.SubBlockFrames; // 480 frames (10 ms)

    private readonly IAudioOutput _output;
    private readonly AudioMixer _mixer;
    private readonly Func<TimelineSnapshot> _snapshotProvider;
    private readonly PeakMeterState _peaks;

    // Lock-free SPSC control mailbox (64 preallocated slots)
    private readonly FeederCmd[] _mailbox = new FeederCmd[64];
    private int _mbWrite;
    private int _mbRead;

    // Preallocated scratch buffers (0 per-block GC allocations)
    private readonly float[] _mixScratch = new float[TargetLeadFrames * AudioMixer.Channels];
    private readonly float[] _oldCrossfadeScratch = new float[MicroCrossfadeFrames * AudioMixer.Channels];

    private readonly Thread? _thread;
    private volatile bool _running;
    private volatile float _masterVolume = 1.0f;

    private TimelineSnapshot _lastMixedSnapshot;
    private long _nextWriteFrame;
    private bool _playing;
    private bool _waitingForSwapAck;

    public AudioFeeder(
        IAudioOutput output,
        AudioMixer mixer,
        Func<TimelineSnapshot> snapshotProvider,
        PeakMeterState? peaks = null,
        bool startBackgroundThread = true)
    {
        _output = output;
        _mixer = mixer;
        _snapshotProvider = snapshotProvider;
        _peaks = peaks ?? new PeakMeterState();
        _lastMixedSnapshot = snapshotProvider();

        if (startBackgroundThread)
        {
            _running = true;
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "NinjaVideo.AudioFeeder"
            };
            _thread.Start();
        }
    }

    public PeakMeterState Peaks => _peaks;
    public long NextWriteTimelineFrame => _nextWriteFrame;

    public float MasterVolume
    {
        get => _masterVolume;
        set => _masterVolume = Math.Clamp(value, 0f, 1.5f);
    }

    public void PostPlay() => EnqueueCommand(new FeederCmd { Kind = FeederCmdKind.Play });
    public void PostPause() => EnqueueCommand(new FeederCmd { Kind = FeederCmdKind.Pause });
    public void PostSeek(TimeCode target)
    {
        long frame = Math.Max(0, (long)Math.Round(target.Seconds * _output.SampleRate));
        EnqueueCommand(new FeederCmd { Kind = FeederCmdKind.Seek, TargetFrame = frame });
    }

    private void EnqueueCommand(FeederCmd cmd)
    {
        int w = Volatile.Read(ref _mbWrite);
        int r = Volatile.Read(ref _mbRead);
        if (w - r >= _mailbox.Length)
        {
            // Mailbox full (64 pending UI commands): coalesce into the latest slot rather than blocking UI.
            _mailbox[(w - 1) & (_mailbox.Length - 1)] = cmd;
            return;
        }
        _mailbox[w & (_mailbox.Length - 1)] = cmd;
        Volatile.Write(ref _mbWrite, w + 1);
    }

    private void RunLoop()
    {
        while (_running)
        {
            StepOnce();
            Thread.Sleep(_playing ? 4 : 10);
        }
    }

    /// <summary>
    /// Executes one deterministic feeder cycle (mailbox drain -> swap/refill).
    /// Safe for both the feeder thread and deterministic test driving.
    /// </summary>
    public void StepOnce()
    {
        DrainMailbox();

        var latest = _snapshotProvider();
        if (!_playing)
        {
            _lastMixedSnapshot = latest;
            return;
        }

        // Reuse handshake: never touch retired standby ring until callback clears pendingSwap
        if (_output.IsSwapPending)
        {
            _waitingForSwapAck = true;
            return;
        }
        _waitingForSwapAck = false;

        // Snapshot changed while playing -> standby-ring swap (coalesced to latest)
        if (latest.Version != _lastMixedSnapshot.Version)
        {
            if (TryPerformStandbySwap(latest, isSeek: false, explicitTargetFrame: 0))
            {
                return;
            }
        }

        // Top up active ring up to TargetLeadFrames ahead of device consumption
        int activeRing = _output.ActiveRing;
        long consumed = _output.ConsumedSamples;
        long bufferedAhead = _nextWriteFrame - consumed;
        if (bufferedAhead < 0)
        {
            // Caught up after underrun
            _nextWriteFrame = consumed;
            bufferedAhead = 0;
        }

        int needed = (int)Math.Min(TargetLeadFrames - bufferedAhead, (long)_output.GetRingWriteAvailable(activeRing));
        while (needed >= MixChunkFrames)
        {
            int chunk = Math.Min(MixChunkFrames, needed);
            double t0 = (double)_nextWriteFrame / _output.SampleRate;
            var dst = _mixScratch.AsSpan(0, chunk * AudioMixer.Channels);

            _mixer.Mix(latest, t0, chunk, dst, MixMode.Realtime, _masterVolume, _peaks);
            ulong written = _output.WriteToRing(activeRing, dst, chunk);
            if (written == 0) break;

            _nextWriteFrame += (long)written;
            needed -= (int)written;
        }

        _lastMixedSnapshot = latest;
    }

    private void DrainMailbox()
    {
        while (true)
        {
            int r = Volatile.Read(ref _mbRead);
            int w = Volatile.Read(ref _mbWrite);
            if (r >= w) break;

            var cmd = _mailbox[r & (_mailbox.Length - 1)];
            Volatile.Write(ref _mbRead, r + 1);

            switch (cmd.Kind)
            {
                case FeederCmdKind.Play:
                {
                    var latest = _snapshotProvider();
                    _lastMixedSnapshot = latest;
                    long pos = _output.ConsumedSamples;
                    PerformBlockingSwapOrPrefill(latest, isSeek: true, targetFrame: pos);
                    _playing = true;
                    _output.SetPlaying(true);
                    break;
                }
                case FeederCmdKind.Pause:
                {
                    _playing = false;
                    _output.SetPlaying(false);
                    _peaks.Update(0f, 0f);
                    break;
                }
                case FeederCmdKind.Seek:
                {
                    var latest = _snapshotProvider();
                    _lastMixedSnapshot = latest;
                    if (_playing)
                    {
                        PerformBlockingSwapOrPrefill(latest, isSeek: true, targetFrame: cmd.TargetFrame);
                    }
                    else
                    {
                        _output.SetPausedPositionFrames(cmd.TargetFrame);
                        _nextWriteFrame = cmd.TargetFrame;
                    }
                    break;
                }
            }
        }
    }

    private void PerformBlockingSwapOrPrefill(TimelineSnapshot snap, bool isSeek, long targetFrame)
    {
        // Wait up to ~25 ms for any in-flight swap acknowledgment (bounded by 1 callback period = 10 ms)
        int spins = 0;
        while (_output.IsSwapPending && spins < 25)
        {
            Thread.Sleep(1);
            spins++;
        }

        TryPerformStandbySwap(snap, isSeek, targetFrame);
    }

    private bool TryPerformStandbySwap(TimelineSnapshot newSnapshot, bool isSeek, long explicitTargetFrame)
    {
        if (_output.IsSwapPending)
            return false;

        int activeRing = _output.ActiveRing;
        int targetRing = 1 - activeRing;
        long consumed = _output.ConsumedSamples;
        long switchFrame = isSeek
            ? explicitTargetFrame
            : Math.Max(consumed, Math.Min(consumed + SwapOffsetFrames, _nextWriteFrame));

        if (!_output.ResetRetiredRing(targetRing, switchFrame))
            return false;

        int prefillFrames = TargetLeadFrames;
        double t0 = (double)switchFrame / _output.SampleRate;
        var newSpan = _mixScratch.AsSpan(0, prefillFrames * AudioMixer.Channels);

        _mixer.Mix(newSnapshot, t0, prefillFrames, newSpan, MixMode.Realtime, _masterVolume, _peaks);

        // 5 ms micro-crossfade splicing old snapshot -> new snapshot at switch point S
        if (!isSeek)
        {
            int xfade = Math.Min(MicroCrossfadeFrames, prefillFrames);
            var oldSpan = _oldCrossfadeScratch.AsSpan(0, xfade * AudioMixer.Channels);
            _mixer.Mix(_lastMixedSnapshot, t0, xfade, oldSpan, MixMode.Realtime, _masterVolume, peaks: null);

            for (int f = 0; f < xfade; f++)
            {
                float alpha = (float)f / xfade;
                float inv = 1.0f - alpha;
                int idx = f * AudioMixer.Channels;
                newSpan[idx] = oldSpan[idx] * inv + newSpan[idx] * alpha;
                newSpan[idx + 1] = oldSpan[idx + 1] * inv + newSpan[idx + 1] * alpha;
            }
        }

        ulong written = _output.WriteToRing(targetRing, newSpan, prefillFrames);
        if (!_output.PublishSwap(targetRing, switchFrame, isSeek))
            return false;

        _lastMixedSnapshot = newSnapshot;
        _nextWriteFrame = switchFrame + (long)written;
        return true;
    }

    public bool IsWaitingForSwapAck => _waitingForSwapAck;

    public void Dispose()
    {
        _running = false;
        _thread?.Join(TimeSpan.FromSeconds(1));
    }
}
