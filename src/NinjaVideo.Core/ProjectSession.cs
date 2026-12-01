namespace NinjaVideo.Core;

/// <summary>
/// Coordinates the active TimelineDocument, CommandStack, CommandJournal, and AutosaveManager.
/// </summary>
public sealed class ProjectSession : IDisposable
{
    private readonly AppDataPaths _paths;
    private readonly CommandStack _stack;
    private readonly AutosaveManager _autosave;
    private CommandJournal? _journal;
    private string? _projectPath;
    private bool _isDirty;

    public ProjectSession(AppDataPaths? paths = null, TimeSpan? autosaveInterval = null)
    {
        _paths = paths ?? new AppDataPaths();
        _stack = new CommandStack(TimelineDocument.CreateDefault());
        _autosave = new AutosaveManager(_stack, autosaveInterval);
        _stack.Committed += OnCommandCommitted;
    }

    public CommandStack Commands => _stack;
    public TimelineDocument Document => _stack.Document;
    public TimelineSnapshot PublishedSnapshot => _stack.PublishedSnapshot;
    public string? ProjectPath => _projectPath;
    public bool IsDirty => _isDirty;
    public AutosaveManager Autosave => _autosave;

    public event Action? StateChanged;

    public void NewProject(ProjectSettings? settings = null)
    {
        _journal = null;
        _projectPath = null;
        _isDirty = false;
        _autosave.ProjectPath = null;
        _stack.Reset(TimelineDocument.CreateDefault(settings));
        _autosave.MarkClean(_stack.PublishedSnapshot.Version);
        StateChanged?.Invoke();
    }

    public (int ReplayedCommands, string LoadedFrom) OpenProject(string projectPath)
    {
        string full = Path.GetFullPath(projectPath);
        var (doc, bytes, loadedFrom) = ProjectSerializer.LoadProjectWithFallback(full);
        string sha = ProjectSerializer.ComputeSha256Hex(bytes);

        string journalPath = full + ".journal";
        var journal = new CommandJournal(journalPath);
        var (replayedDoc, replayedCount) = journal.ReplayIfMatches(doc, sha);

        _projectPath = full;
        _autosave.ProjectPath = full;
        _stack.Reset(replayedDoc);

        if (replayedCount > 0)
        {
            // Persist recovered state atomically and reset journal cleanly.
            ProjectSerializer.SaveProject(full, replayedDoc, _paths);
            byte[] savedBytes = ProjectSerializer.SerializeToUtf8Bytes(replayedDoc);
            journal.Reset(ProjectSerializer.ComputeSha256Hex(savedBytes));
        }
        else
        {
            journal.Reset(sha);
        }

        _journal = journal;
        _isDirty = false;
        _autosave.MarkClean(_stack.PublishedSnapshot.Version);
        StateChanged?.Invoke();
        return (replayedCount, loadedFrom);
    }

    public void SaveProject(string? newPath = null)
    {
        string target = Path.GetFullPath(newPath ?? _projectPath
            ?? throw new InvalidOperationException("No project path specified."));

        var snap = _stack.PublishedSnapshot;
        ProjectSerializer.SaveProject(target, snap.Document, _paths);
        byte[] savedBytes = ProjectSerializer.SerializeToUtf8Bytes(snap.Document);
        string sha = ProjectSerializer.ComputeSha256Hex(savedBytes);

        _projectPath = target;
        _autosave.ProjectPath = target;
        _autosave.MarkClean(snap.Version);

        _journal ??= new CommandJournal(target + ".journal");
        _journal.Reset(sha);

        _isDirty = false;
        StateChanged?.Invoke();
    }

    public void RestoreFromRecovery(TimelineDocument recoveredDoc, string? originalPath)
    {
        _projectPath = originalPath;
        _autosave.ProjectPath = originalPath;
        _stack.Reset(recoveredDoc);
        _isDirty = true;
        if (!string.IsNullOrWhiteSpace(originalPath))
        {
            _journal = new CommandJournal(originalPath + ".journal");
        }
        StateChanged?.Invoke();
    }

    private void OnCommandCommitted(TimelineSnapshot snapshot, ITimelineCommand? command)
    {
        _isDirty = true;
        if (command is not null && _journal is not null)
        {
            try
            {
                _journal.Append(command);
            }
            catch
            {
                // Journal append failure shouldn't crash UI; autosave still covers state.
            }
        }
        StateChanged?.Invoke();
    }

    public void Dispose()
    {
        _stack.Committed -= OnCommandCommitted;
        _autosave.Dispose();
    }
}
