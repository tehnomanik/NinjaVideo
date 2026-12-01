namespace NinjaVideo.Audio;

public enum PlaybackState
{
    Paused,
    Playing,
    Scrubbing
}

public enum MixMode
{
    Realtime,
    Offline
}

/// <summary>
/// Audio output device abstraction (backed by pure-C miniaudio + SPSC ring shim).
/// </summary>
public interface IAudioOutput : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }
    bool IsDeviceReady { get; }
    bool IsPlaying { get; }
    long ConsumedSamples { get; }
    long OutputLatencyFrames { get; }
    long AudioDropouts { get; }
    long SwapsApplied { get; }
    int ActiveRing { get; }
    bool IsSwapPending { get; }

    void SetPlaying(bool playing);
    void SetPausedPositionFrames(long timelineFrame);
    void CalibrateLatency();

    ulong GetRingWriteAvailable(int ringIdx);
    ulong GetRingWriteIndex(int ringIdx);
    ulong GetRingReadIndex(int ringIdx);
    bool ResetRetiredRing(int ringIdx, long baseTimelineFrame);
    ulong WriteToRing(int ringIdx, ReadOnlySpan<float> interleavedSamples, int frameCount);
    bool PublishSwap(int targetRing, long switchTimelineFrame, bool isSeek);
    void PumpFrames(int frameCount, Span<float> outputSamples);
}
