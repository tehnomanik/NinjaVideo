namespace NinjaVideo.Audio;

public enum PlaybackState
{
    Paused,
    Playing,
    Scrubbing
}

/// <summary>
/// Audio output device abstraction (implemented via miniaudio pure-C shim in M2).
/// </summary>
public interface IAudioOutput : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }
    long DeviceConsumedFrames { get; }
    void Start();
    void Stop();
}
