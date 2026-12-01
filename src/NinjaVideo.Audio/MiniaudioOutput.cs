using System.Diagnostics;

namespace NinjaVideo.Audio;

/// <summary>
/// Pure-C miniaudio + lock-free double-SPSC ring output implementation.
/// Supports both real hardware audio playback and deterministic null-device pumping for tests.
/// </summary>
public sealed unsafe class MiniaudioOutput : IAudioOutput
{
    public const int DefaultSampleRate = 48000;
    public const int DefaultChannels = 2;
    public const ulong DefaultRingCapacityFrames = 48000; // 1.0 s @ 48 kHz

    private IntPtr _engine;
    private bool _disposed;

    public MiniaudioOutput(
        bool useNullDevice = false,
        int sampleRate = DefaultSampleRate,
        int channels = DefaultChannels,
        ulong ringCapacityFrames = DefaultRingCapacityFrames)
    {
        SampleRate = sampleRate;
        Channels = channels;
        IsNullDevice = useNullDevice;

        _engine = AudioNative.nv_audio_create((uint)sampleRate, (uint)channels, ringCapacityFrames, useNullDevice ? 1 : 0);
        if (_engine == IntPtr.Zero)
            throw new InvalidOperationException("Failed to initialize native NinjaVideo audio engine.");

        if (!useNullDevice && AudioNative.nv_audio_is_device_ready(_engine) == 0)
        {
            // Fall back cleanly to null-device mode on headless machines without audio hardware.
            AudioNative.nv_audio_destroy(_engine);
            IsNullDevice = true;
            _engine = AudioNative.nv_audio_create((uint)sampleRate, (uint)channels, ringCapacityFrames, 1);
            if (_engine == IntPtr.Zero)
                throw new InvalidOperationException("Failed to initialize fallback null audio engine.");
        }
    }

    public int SampleRate { get; }
    public int Channels { get; }
    public bool IsNullDevice { get; }
    public bool IsDeviceReady => _engine != IntPtr.Zero && AudioNative.nv_audio_is_device_ready(_engine) != 0;
    public bool IsPlaying => _engine != IntPtr.Zero && AudioNative.nv_audio_get_playing(_engine) != 0;
    public long ConsumedSamples => _engine != IntPtr.Zero ? AudioNative.nv_audio_get_consumed_samples(_engine) : 0;
    public long OutputLatencyFrames => _engine != IntPtr.Zero ? AudioNative.nv_audio_get_output_latency_frames(_engine) : 0;
    public long AudioDropouts => _engine != IntPtr.Zero ? (long)AudioNative.nv_audio_get_dropouts(_engine) : 0;
    public long SwapsApplied => _engine != IntPtr.Zero ? (long)AudioNative.nv_audio_get_swaps_applied(_engine) : 0;
    public int ActiveRing => _engine != IntPtr.Zero ? AudioNative.nv_audio_get_active_ring(_engine) : 0;
    public bool IsSwapPending => _engine != IntPtr.Zero && AudioNative.nv_audio_is_swap_pending(_engine) != 0;

    public void SetPlaying(bool playing)
    {
        if (_engine != IntPtr.Zero)
            AudioNative.nv_audio_set_playing(_engine, playing ? 1 : 0);
    }

    public void SetPausedPositionFrames(long timelineFrame)
    {
        if (_engine != IntPtr.Zero)
            AudioNative.nv_audio_set_paused_consumed_samples(_engine, timelineFrame);
    }

    public void CalibrateLatency()
    {
        if (_engine == IntPtr.Zero || IsNullDevice)
        {
            if (_engine != IntPtr.Zero)
                AudioNative.nv_audio_set_output_latency_frames(_engine, 0);
            return;
        }

        // Measure min observed skew between wall clock and device-consumed counter (clamped to [0, 100 ms]).
        long baseSamples = ConsumedSamples;
        var sw = Stopwatch.StartNew();
        long minSkewFrames = long.MaxValue;

        for (int i = 0; i < 6; i++)
        {
            Thread.Sleep(15);
            long wallFrames = (long)(sw.Elapsed.TotalSeconds * SampleRate);
            long devFrames = ConsumedSamples - baseSamples;
            long skew = Math.Max(0, wallFrames - devFrames);
            if (skew < minSkewFrames)
                minSkewFrames = skew;
        }

        long maxClamp = (long)(0.100 * SampleRate); // 100 ms
        long calibrated = Math.Clamp(minSkewFrames == long.MaxValue ? 480 : minSkewFrames, 0, maxClamp);
        AudioNative.nv_audio_set_output_latency_frames(_engine, calibrated);
    }

    public ulong GetRingWriteAvailable(int ringIdx) =>
        _engine != IntPtr.Zero ? AudioNative.nv_audio_ring_write_available(_engine, ringIdx) : 0;

    public ulong GetRingWriteIndex(int ringIdx) =>
        _engine != IntPtr.Zero ? AudioNative.nv_audio_ring_get_write_index(_engine, ringIdx) : 0;

    public ulong GetRingReadIndex(int ringIdx) =>
        _engine != IntPtr.Zero ? AudioNative.nv_audio_ring_get_read_index(_engine, ringIdx) : 0;

    public bool ResetRetiredRing(int ringIdx, long baseTimelineFrame) =>
        _engine != IntPtr.Zero && AudioNative.nv_audio_ring_reset_retired(_engine, ringIdx, baseTimelineFrame) != 0;

    public ulong WriteToRing(int ringIdx, ReadOnlySpan<float> interleavedSamples, int frameCount)
    {
        if (_engine == IntPtr.Zero || frameCount <= 0) return 0;
        fixed (float* ptr = interleavedSamples)
        {
            return AudioNative.nv_audio_ring_write(_engine, ringIdx, ptr, (ulong)frameCount);
        }
    }

    public bool PublishSwap(int targetRing, long switchTimelineFrame, bool isSeek) =>
        _engine != IntPtr.Zero &&
        AudioNative.nv_audio_publish_swap(_engine, targetRing, switchTimelineFrame, isSeek ? 1 : 0) != 0;

    public void PumpFrames(int frameCount, Span<float> outputSamples)
    {
        if (_engine == IntPtr.Zero || frameCount <= 0) return;
        if (outputSamples.IsEmpty)
        {
            AudioNative.nv_audio_pump_frames(_engine, (uint)frameCount, null);
            return;
        }
        fixed (float* ptr = outputSamples)
        {
            AudioNative.nv_audio_pump_frames(_engine, (uint)frameCount, ptr);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_engine != IntPtr.Zero)
        {
            AudioNative.nv_audio_destroy(_engine);
            _engine = IntPtr.Zero;
        }
    }
}
