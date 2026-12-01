using NinjaVideo.Core;

namespace NinjaVideo.Audio;

/// <summary>
/// Master playback clock driven by the pure-C device-consumed sample counter when playing,
/// or the UI playhead when paused/scrubbing.
/// </summary>
public sealed class MasterClock
{
    private readonly IAudioOutput _output;
    private long _pausedFlicks;
    private int _state = (int)PlaybackState.Paused;

    public MasterClock(IAudioOutput output)
    {
        _output = output;
    }

    public PlaybackState State
    {
        get => (PlaybackState)Volatile.Read(ref _state);
        set => Volatile.Write(ref _state, (int)value);
    }

    public TimeCode PausedPosition
    {
        get => new(Interlocked.Read(ref _pausedFlicks));
        set => Interlocked.Exchange(ref _pausedFlicks, Math.Max(0, value.Flicks));
    }

    public double NowSeconds
    {
        get
        {
            if (State == PlaybackState.Playing)
            {
                long effectiveFrames = Math.Max(0, _output.ConsumedSamples - _output.OutputLatencyFrames);
                return (double)effectiveFrames / _output.SampleRate;
            }
            return PausedPosition.Seconds;
        }
    }

    public TimeCode NowTimeCode => TimeCode.FromSeconds(NowSeconds);
}
