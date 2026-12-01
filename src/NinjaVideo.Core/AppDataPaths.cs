namespace NinjaVideo.Core;

public sealed class AppDataPaths
{
    public string RootDir { get; }
    public string CacheDir => Path.Combine(RootDir, "cache");
    public string ProjectsDir => Path.Combine(RootDir, "projects");
    public string LogsDir => Path.Combine(RootDir, "logs");

    public AppDataPaths(string? rootOverride = null)
    {
        RootDir = !string.IsNullOrWhiteSpace(rootOverride)
            ? Path.GetFullPath(rootOverride)
            : ResolveDefaultRoot();
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(CacheDir);
        Directory.CreateDirectory(ProjectsDir);
        Directory.CreateDirectory(LogsDir);
    }

    public string GetManifestPath(string projectId) =>
        Path.Combine(ProjectsDir, $"{projectId}.manifest");

    private static string ResolveDefaultRoot()
    {
        var envOverride = Environment.GetEnvironmentVariable("NINJAVIDEO_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride);

        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "NinjaVideo");
        }
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, "Library", "Application Support", "NinjaVideo");
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(xdg))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            xdg = Path.Combine(home, ".local", "share");
        }
        return Path.Combine(xdg, "NinjaVideo");
    }
}
