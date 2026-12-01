using System.Reflection;
using System.Runtime.InteropServices;

namespace NinjaVideo.Audio;

internal static unsafe partial class AudioNative
{
    private const string LibName = "ninjavideo_audio";

    static AudioNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(AudioNative).Assembly, ResolveLibrary);
    }

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibName, StringComparison.Ordinal))
            return IntPtr.Zero;

        string fileName = OperatingSystem.IsWindows()
            ? "ninjavideo_audio.dll"
            : OperatingSystem.IsMacOS() ? "libninjavideo_audio.dylib" : "libninjavideo_audio.so";

        string platform = OperatingSystem.IsWindows()
            ? "win64"
            : OperatingSystem.IsMacOS()
                ? (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osxarm64" : "osx64")
                : "linux64";

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "miniaudio", platform, fileName),
            Path.Combine(AppContext.BaseDirectory, fileName)
        };

        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
            {
                candidates.Add(Path.Combine(dir.FullName, "tools", "miniaudio", platform, fileName));
            }
        }

        foreach (string path in candidates)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out IntPtr handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    [LibraryImport(LibName)]
    public static partial IntPtr nv_audio_create(uint sample_rate, uint channels, ulong ring_capacity_frames, int use_null_device);

    [LibraryImport(LibName)]
    public static partial void nv_audio_destroy(IntPtr engine);

    [LibraryImport(LibName)]
    public static partial int nv_audio_is_device_ready(IntPtr engine);

    [LibraryImport(LibName)]
    public static partial void nv_audio_set_playing(IntPtr engine, int is_playing);

    [LibraryImport(LibName)]
    public static partial int nv_audio_get_playing(IntPtr engine);

    [LibraryImport(LibName)]
    public static partial int nv_audio_get_active_ring(IntPtr engine);

    [LibraryImport(LibName)]
    public static partial int nv_audio_is_swap_pending(IntPtr engine);

    [LibraryImport(LibName)]
    public static partial ulong nv_audio_ring_write_available(IntPtr engine, int ring_idx);

    [LibraryImport(LibName)]
    public static partial ulong nv_audio_ring_read_available(IntPtr engine, int ring_idx);

    [LibraryImport(LibName)]
    public static partial ulong nv_audio_ring_get_write_index(IntPtr engine, int ring_idx);

    [LibraryImport(LibName)]
    public static partial ulong nv_audio_ring_get_read_index(IntPtr engine, int ring_idx);

    [LibraryImport(LibName)]
    public static partial int nv_audio_ring_reset_retired(IntPtr engine, int ring_idx, long base_timeline_frame);

    [LibraryImport(LibName)]
    public static partial ulong nv_audio_ring_write(IntPtr engine, int ring_idx, float* interleaved_samples, ulong frame_count);

    [LibraryImport(LibName)]
    public static partial int nv_audio_publish_swap(IntPtr engine, int target_ring, long switch_timeline_frame, int is_seek);

    [LibraryImport(LibName)]
    public static partial long nv_audio_get_consumed_samples(IntPtr engine);

    [LibraryImport(LibName)]
    public static partial void nv_audio_set_paused_consumed_samples(IntPtr engine, long timeline_frame);

    [LibraryImport(LibName)]
    public static partial long nv_audio_get_output_latency_frames(IntPtr engine);

    [LibraryImport(LibName)]
    public static partial void nv_audio_set_output_latency_frames(IntPtr engine, long latency_frames);

    [LibraryImport(LibName)]
    public static partial ulong nv_audio_get_dropouts(IntPtr engine);

    [LibraryImport(LibName)]
    public static partial ulong nv_audio_get_swaps_applied(IntPtr engine);

    [LibraryImport(LibName)]
    public static partial void nv_audio_pump_frames(IntPtr engine, uint frame_count, float* out_samples);
}
