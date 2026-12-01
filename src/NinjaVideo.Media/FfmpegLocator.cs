using System.Runtime.InteropServices;

namespace NinjaVideo.Media;

public sealed record FfmpegBinaries(string FfmpegPath, string FfprobePath);

/// <summary>
/// Resolves bundled static ffmpeg/ffprobe binaries (app-local first, then env/repo, then PATH fallback).
/// </summary>
public static class FfmpegLocator
{
    public static string PlatformFolder
    {
        get
        {
            if (OperatingSystem.IsWindows()) return "win64";
            if (OperatingSystem.IsMacOS())
                return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osxarm64" : "osx64";
            return "linux64";
        }
    }

    public static FfmpegBinaries Resolve()
    {
        if (TryResolve(out var binaries) && binaries is not null)
            return binaries;

        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        throw new FileNotFoundException(
            $"Unable to locate ffmpeg{exeExt} and ffprobe{exeExt}. Expected in tools/ffmpeg/{PlatformFolder}/ or on PATH.");
    }

    public static bool TryResolve(out FfmpegBinaries? binaries)
    {
        binaries = null;
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        string ffmpegName = "ffmpeg" + exeExt;
        string ffprobeName = "ffprobe" + exeExt;

        var searchDirs = new List<string>();

        // 1. App-local bundled directory
        string baseDir = AppContext.BaseDirectory;
        searchDirs.Add(Path.Combine(baseDir, "tools", "ffmpeg", PlatformFolder));
        searchDirs.Add(baseDir);

        // 2. Explicit environment override
        string? envDir = Environment.GetEnvironmentVariable("NINJAVIDEO_FFMPEG_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
            searchDirs.Add(Path.GetFullPath(envDir));

        // 3. Walk up from BaseDirectory / CurrentDirectory to locate workspace tools/ffmpeg/<platform>
        foreach (string start in new[] { baseDir, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "tools", "ffmpeg", PlatformFolder);
                if (Directory.Exists(candidate))
                {
                    searchDirs.Add(candidate);
                    break;
                }
            }
        }

        foreach (string dir in searchDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string ff = Path.Combine(dir, ffmpegName);
            string fp = Path.Combine(dir, ffprobeName);
            if (File.Exists(ff) && File.Exists(fp))
            {
                binaries = new FfmpegBinaries(ff, fp);
                return true;
            }
        }

        // 4. System PATH fallback
        string? pathFfmpeg = FindOnPath(ffmpegName);
        string? pathFfprobe = FindOnPath(ffprobeName);
        if (pathFfmpeg is not null && pathFfprobe is not null)
        {
            binaries = new FfmpegBinaries(pathFfmpeg, pathFfprobe);
            return true;
        }

        return false;
    }

    private static string? FindOnPath(string binaryName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;

        foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(segment.Trim(), binaryName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
            }
        }
        return null;
    }
}
