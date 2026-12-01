namespace NinjaVideo.Core;

public sealed record CrashRecoveryInfo(
    string LogPath,
    string? RecoveryProjectPath,
    string? OriginalProjectPath,
    string ExceptionSummary,
    DateTime TimestampUtc);

/// <summary>
/// Writes crash logs and emergency snapshots on unhandled exceptions,
/// and surfaces recovery state (including unsaved scratch autosaves after hard kill) on startup.
/// </summary>
public sealed class CrashRecoveryService
{
    private readonly AppDataPaths _paths;

    public CrashRecoveryService(AppDataPaths? paths = null)
    {
        _paths = paths ?? new AppDataPaths();
    }

    private string MarkerPath => Path.Combine(_paths.LogsDir, "crash-marker.json");
    private string EmergencyProjectPath => Path.Combine(_paths.LogsDir, "crash-recovery.nvp");

    public CrashRecoveryInfo RecordCrash(
        Exception exception,
        TimelineDocument? currentDocument,
        string? activeProjectPath)
    {
        _paths.EnsureDirectoriesExist();

        var now = DateTime.UtcNow;
        string logPath = Path.Combine(_paths.LogsDir, $"crash-{now:yyyyMMdd-HHmmss-fff}.log");
        string logBody = $"""
            NinjaVideo Crash Report ({now:O})
            ActiveProject: {activeProjectPath ?? "<unsaved>"}
            Exception: {exception}
            """;

        AtomicFile.WriteAllTextAtomic(logPath, logBody);

        string? savedRecoveryPath = null;
        if (currentDocument is not null)
        {
            byte[] bytes = ProjectSerializer.SerializeToUtf8Bytes(currentDocument);
            AtomicFile.WriteAllBytesAtomic(EmergencyProjectPath, bytes);
            savedRecoveryPath = EmergencyProjectPath;
        }

        var info = new CrashRecoveryInfo(
            logPath,
            savedRecoveryPath,
            activeProjectPath,
            $"{exception.GetType().Name}: {exception.Message}",
            now);

        string markerJson = System.Text.Json.JsonSerializer.Serialize(info, ProjectSerializer.CommandJsonOptions);
        AtomicFile.WriteAllTextAtomic(MarkerPath, markerJson);
        return info;
    }

    public CrashRecoveryInfo? CheckPendingRecovery()
    {
        if (File.Exists(MarkerPath))
        {
            try
            {
                string json = File.ReadAllText(MarkerPath);
                var info = System.Text.Json.JsonSerializer.Deserialize<CrashRecoveryInfo>(
                    json, ProjectSerializer.CommandJsonOptions);
                if (info is not null) return info;
            }
            catch
            {
                // Fall through to unsaved scratch autosave check
            }
        }

        if (Directory.Exists(_paths.LogsDir))
        {
            var latestScratch = Directory.GetFiles(_paths.LogsDir, $"{AutosaveManager.UnsavedScratchPrefix}*.nvp")
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();

            if (latestScratch is not null)
            {
                return new CrashRecoveryInfo(
                    LogPath: string.Empty,
                    RecoveryProjectPath: latestScratch.FullName,
                    OriginalProjectPath: null,
                    ExceptionSummary: "Previous session terminated unexpectedly",
                    TimestampUtc: latestScratch.LastWriteTimeUtc);
            }
        }

        return null;
    }

    public TimelineDocument? LoadRecoveryDocument(CrashRecoveryInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.RecoveryProjectPath) || !File.Exists(info.RecoveryProjectPath))
            return null;

        byte[] bytes = File.ReadAllBytes(info.RecoveryProjectPath);
        return ProjectSerializer.DeserializeFromUtf8Bytes(bytes);
    }

    public void ClearPendingRecovery()
    {
        try { if (File.Exists(MarkerPath)) File.Delete(MarkerPath); } catch { }
        try { if (File.Exists(EmergencyProjectPath)) File.Delete(EmergencyProjectPath); } catch { }
        if (Directory.Exists(_paths.LogsDir))
        {
            foreach (string file in Directory.GetFiles(_paths.LogsDir, $"{AutosaveManager.UnsavedScratchPrefix}*.nvp"))
            {
                try { File.Delete(file); } catch { }
            }
        }
    }
}
