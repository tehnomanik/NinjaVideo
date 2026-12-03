using System.Diagnostics;
using System.Runtime.InteropServices;
using NinjaVideo.Audio;
using NinjaVideo.Core;
using SkiaSharp;

namespace NinjaVideo.Compositing;

public sealed record PlaybackTelemetry(
    PlaybackState State,
    TimeCode Playhead,
    double AvDriftMs,
    long DroppedVideoFrames,
    long AudioDropouts,
    int LadderLevel,
    string LadderDescription,
    int PreviewWidth,
    int PreviewHeight,
    double LastRenderMs,
    float PeakLeft,
    float PeakRight);

/// <summary>
/// Coordinates MasterClock, AudioFeeder, PreviewFrameResolver, Compositor, DegradationLadder,
/// and the background PresentLoop (double-buffered SKBitmap -> UI WriteableBitmap).
/// </summary>
public sealed class PlaybackController : IDisposable
{
    public const int BasePreviewWidth = 960;
    public const int BasePreviewHeight = 540;

    private readonly IAudioOutput _audioOutput;
    private readonly MasterClock _clock;
    private readonly AudioFeeder _feeder;
    private readonly PreviewFrameResolver _resolver;
    private readonly ICompositor _compositor;
    private readonly Func<TimelineSnapshot> _snapshotProvider;
    private readonly DegradationLadder _ladder = new();

    private readonly object _presentLock = new();
    private SKBitmap? _frontBitmap;
    private SKBitmap? _backBitmap;

    private readonly Thread _presentThread;
    private readonly AutoResetEvent _presentWake = new(false);
    private volatile bool _running = true;
    private volatile bool _hasPendingRedraw = true;
    private bool _hasValidFrontFrame;
    private PlaybackState _preScrubState = PlaybackState.Paused;

    private long _lastRenderedFrameIndex = -1;
    private long _lastRenderedSnapshotVersion = -1;
    private int _lastRenderedW;
    private int _lastRenderedH;
    private bool _lastFrameHadMissOrStale;
    private long _presentTickCount;
    private long _droppedVideoFrames;
    private double _lastAvDriftMs;
    private double _lastRenderMs;

    public PlaybackController(
        IAudioOutput audioOutput,
        MasterClock clock,
        AudioFeeder feeder,
        PreviewFrameResolver resolver,
        ICompositor compositor,
        Func<TimelineSnapshot> snapshotProvider)
    {
        _audioOutput = audioOutput;
        _clock = clock;
        _feeder = feeder;
        _resolver = resolver;
        _compositor = compositor;
        _snapshotProvider = snapshotProvider;

        _presentThread = new Thread(PresentLoop)
        {
            IsBackground = true,
            Name = "NinjaVideo.PresentLoop"
        };
        _presentThread.Start();
    }

    public PlaybackState State => _clock.State;
    public MasterClock Clock => _clock;
    public DegradationLadder Ladder => _ladder;
    public long DroppedVideoFrames => Interlocked.Read(ref _droppedVideoFrames);
    public double LastAvDriftMs => Volatile.Read(ref _lastAvDriftMs);

    public event Action<PlaybackTelemetry>? FrameReady;
    public event Action<PlaybackTelemetry>? TelemetryUpdated;

    public void WithFrontBitmap(Action<SKBitmap> reader)
    {
        lock (_presentLock)
        {
            if (_frontBitmap is not null)
                reader(_frontBitmap);
        }
    }

    public void Play()
    {
        if (_clock.State == PlaybackState.Playing) return;
        _clock.State = PlaybackState.Playing;
        _feeder.PostPlay();
        SignalRedraw();
    }

    public void Pause()
    {
        if (_clock.State == PlaybackState.Paused) return;
        var currentPos = _clock.NowTimeCode;
        _clock.PausedPosition = currentPos;
        _clock.State = PlaybackState.Paused;
        _feeder.PostPause();
        SignalRedraw();
    }

    public void TogglePlayPause()
    {
        if (_clock.State == PlaybackState.Playing)
            Pause();
        else
            Play();
    }

    public void Seek(TimeCode target)
    {
        var clamped = TimeCode.Max(TimeCode.Zero, target);
        _clock.PausedPosition = clamped;
        _feeder.PostSeek(clamped);
        SignalRedraw();
    }

    public void BeginScrub()
    {
        if (_clock.State == PlaybackState.Scrubbing) return;
        _preScrubState = _clock.State;
        if (_preScrubState == PlaybackState.Playing)
        {
            _clock.PausedPosition = _clock.NowTimeCode;
            _feeder.PostPause();
        }
        _clock.State = PlaybackState.Scrubbing;
        SignalRedraw();
    }

    public void ScrubTo(TimeCode target)
    {
        var clamped = TimeCode.Max(TimeCode.Zero, target);
        _clock.PausedPosition = clamped;
        _feeder.PostSeek(clamped);
        SignalRedraw();
    }

    public void EndScrub()
    {
        if (_clock.State != PlaybackState.Scrubbing) return;
        var pos = _clock.PausedPosition;
        if (_preScrubState == PlaybackState.Playing)
        {
            _clock.State = PlaybackState.Playing;
            _feeder.PostSeek(pos);
            _feeder.PostPlay();
        }
        else
        {
            _clock.State = PlaybackState.Paused;
        }
        SignalRedraw();
    }

    public void NotifySnapshotChanged() => SignalRedraw();

    private void SignalRedraw()
    {
        _hasPendingRedraw = true;
        try { _presentWake.Set(); } catch (ObjectDisposedException) { }
    }

    public void SetMasterVolume(float volume) => _feeder.MasterVolume = volume;

    private void PresentLoop()
    {
        bool timerPeriodSet = TrySetWindowsTimerPeriod(true);
        long nextTickTimestamp = Stopwatch.GetTimestamp();
        PlaybackState prevLoopState = _clock.State;
        try
        {
            while (_running)
            {
                var snap = _snapshotProvider();
                double fps = snap.Document.Settings.Fps.ToDouble();
                double tickIntervalSec = 1.0 / Math.Min(60.0, Math.Max(1.0, fps));
                long intervalTicks = Math.Max(1L, (long)Math.Round(tickIntervalSec * Stopwatch.Frequency));
                double budgetMs = tickIntervalSec * 1000.0;

                var state = _clock.State;
                long tickNow = Stopwatch.GetTimestamp();
                if (state != prevLoopState ||
                    tickNow - nextTickTimestamp > intervalTicks * 2 ||
                    nextTickTimestamp - tickNow > intervalTicks * 2)
                {
                    nextTickTimestamp = tickNow;
                }
                prevLoopState = state;
                var currentTime = _clock.NowTimeCode;

                // Stop cleanly at timeline end if playing past end (when timeline has clips)
                var totalDur = snap.Document.TotalDuration;
                if (state == PlaybackState.Playing && totalDur > TimeCode.Zero && currentTime >= totalDur)
                {
                    _clock.PausedPosition = totalDur;
                    _clock.State = PlaybackState.Paused;
                    _feeder.PostPause();
                    state = PlaybackState.Paused;
                    currentTime = totalDur;
                    _hasPendingRedraw = true;
                }

                long frameIdx = currentTime.TotalFrames(snap.Document.Settings.Fps);
                long tickNo = _presentTickCount++;

                double scale = _ladder.ResolutionScale;
                int targetW = Math.Max(2, (int)Math.Round(BasePreviewWidth * scale));
                int targetH = Math.Max(2, (int)Math.Round(BasePreviewHeight * scale));

                bool strideSkip = state == PlaybackState.Playing && _ladder.FrameStride > 1 && (tickNo % _ladder.FrameStride) != 0;
                bool dirty = _hasPendingRedraw ||
                             frameIdx != _lastRenderedFrameIndex ||
                             snap.Version != _lastRenderedSnapshotVersion ||
                             targetW != _lastRenderedW ||
                             targetH != _lastRenderedH ||
                             _lastFrameHadMissOrStale;

                if (dirty && !strideSkip)
                {
                    _hasPendingRedraw = false;
                    EnsureBitmaps(targetW, targetH);

                    var renderSw = Stopwatch.StartNew();
                    var info = _compositor.Render(snap, currentTime, _backBitmap!, _resolver);
                    renderSw.Stop();

                    double renderMs = renderSw.Elapsed.TotalMilliseconds;
                    Volatile.Write(ref _lastRenderMs, renderMs);

                    if (state == PlaybackState.Playing)
                    {
                        _ladder.RecordFrameTiming(renderMs, budgetMs, tickIntervalSec);
                        if (info.UsedStaleFrame)
                        {
                            Interlocked.Increment(ref _droppedVideoFrames);
                        }
                        double idealSec = currentTime.Seconds;
                        double actualAudioSec = _clock.NowSeconds;
                        Volatile.Write(ref _lastAvDriftMs, (idealSec - actualAudioSec) * 1000.0);
                    }
                    else
                    {
                        Volatile.Write(ref _lastAvDriftMs, 0.0);
                    }

                    bool blankDecodeMiss = info.ActiveVideoLayers > 0 && info.DrawnVideoLayers == 0;
                    bool holdPreviousFrame = blankDecodeMiss && _hasValidFrontFrame;

                    _lastRenderedFrameIndex = frameIdx;
                    _lastRenderedSnapshotVersion = snap.Version;
                    _lastRenderedW = targetW;
                    _lastRenderedH = targetH;
                    _lastFrameHadMissOrStale = info.UsedStaleFrame || blankDecodeMiss || (info.ActiveVideoLayers > 0 && state != PlaybackState.Paused);

                    var telemetry = BuildTelemetry(state, currentTime, targetW, targetH);
                    if (!holdPreviousFrame)
                    {
                        // Swap back <-> front so UI reads a stable front bitmap
                        lock (_presentLock)
                        {
                            (_frontBitmap, _backBitmap) = (_backBitmap, _frontBitmap);
                        }
                        _hasValidFrontFrame = info.DrawnVideoLayers > 0;
                        FrameReady?.Invoke(telemetry);
                    }
                    TelemetryUpdated?.Invoke(telemetry);
                }
                else if (state == PlaybackState.Playing)
                {
                    var telemetry = BuildTelemetry(state, currentTime, targetW, targetH);
                    TelemetryUpdated?.Invoke(telemetry);
                }

                // Update decoder neighborhood & lookahead prefetch AFTER Render so current-frame misses are prioritized first
                _resolver.UpdateWindowAndPrefetch(snap, currentTime, state);

                nextTickTimestamp += intervalTicks;
                if (state != PlaybackState.Playing)
                {
                    if (!_hasPendingRedraw && !_lastFrameHadMissOrStale)
                    {
                        _presentWake.WaitOne(16);
                    }
                    else
                    {
                        WaitUntilDeadline(nextTickTimestamp, state);
                    }
                    // Never carry scrub/seek deadline ahead-debt into resumed playback
                    nextTickTimestamp = Stopwatch.GetTimestamp();
                }
                else
                {
                    WaitUntilDeadline(nextTickTimestamp, state);
                }
            }
        }
        finally
        {
            if (timerPeriodSet)
                TrySetWindowsTimerPeriod(false);
        }
    }

    private void WaitUntilDeadline(long deadlineTimestamp, PlaybackState state)
    {
        while (_running)
        {
            if (state != PlaybackState.Playing && _hasPendingRedraw)
                return;

            long remTicks = deadlineTimestamp - Stopwatch.GetTimestamp();
            if (remTicks <= 0)
                return;

            double remMs = remTicks * 1000.0 / Stopwatch.Frequency;
            if (remMs > 2.2)
            {
                int sleepMs = Math.Max(1, (int)(remMs - 1.5));
                if (_presentWake.WaitOne(sleepMs) && state != PlaybackState.Playing)
                    return;
            }
            else
            {
                Thread.SpinWait(25);
            }
        }
    }

    private static bool TrySetWindowsTimerPeriod(bool enable)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return (enable ? NativeTimerBeginPeriod(1) : NativeTimerEndPeriod(1)) == 0;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint NativeTimerBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint NativeTimerEndPeriod(uint uPeriod);

    private PlaybackTelemetry BuildTelemetry(PlaybackState state, TimeCode t, int w, int h) =>
        new(
            state,
            t,
            Volatile.Read(ref _lastAvDriftMs),
            Interlocked.Read(ref _droppedVideoFrames),
            _audioOutput.AudioDropouts,
            _ladder.CurrentLevel,
            _ladder.Description,
            w,
            h,
            Volatile.Read(ref _lastRenderMs),
            _feeder.Peaks.Left,
            _feeder.Peaks.Right);

    private void EnsureBitmaps(int width, int height)
    {
        if (_backBitmap is not null && _backBitmap.Width == width && _backBitmap.Height == height)
            return;

        lock (_presentLock)
        {
            _backBitmap?.Dispose();
            _frontBitmap?.Dispose();
            _backBitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            _frontBitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            _hasValidFrontFrame = false;
        }
    }

    public void Dispose()
    {
        if (!_running) return;
        _running = false;
        try { _presentWake.Set(); } catch (ObjectDisposedException) { }
        _presentThread.Join(TimeSpan.FromSeconds(1));
        lock (_presentLock)
        {
            _frontBitmap?.Dispose();
            _backBitmap?.Dispose();
            _frontBitmap = null;
            _backBitmap = null;
        }
        _presentWake.Dispose();
    }
}
