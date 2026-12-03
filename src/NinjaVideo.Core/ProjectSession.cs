namespace NinjaVideo.Core;

public readonly record struct OpenProjectResult(
    int ReplayedCommands,
    string LoadedFrom,
    string? Warning);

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
        _autosave = new AutosaveManager(_stack, autosaveInterval, _paths);
        _stack.Committed += OnCommandCommitted;
    }

    public CommandStack Commands => _stack;
    public TimelineDocument Document => _stack.Document;
    public TimelineDocument? TransactionBaseDocument => _stack.TransactionBaseDocument;
    public TimelineSnapshot PublishedSnapshot => _stack.PublishedSnapshot;
    public string? ProjectPath => _projectPath;
    public bool IsDirty => _isDirty;
    public AutosaveManager Autosave => _autosave;

    public event Action? StateChanged;
    public event Action? PreviewUpdated;

    public void BeginTransaction(string title) => _stack.BeginTransaction(title);

    public void PreviewInTransaction(ITimelineCommand command)
    {
        _stack.PreviewInTransaction(command);
        PreviewUpdated?.Invoke();
    }

    public void CommitTransaction() => _stack.CommitTransaction();

    public void CancelTransaction()
    {
        if (!_stack.IsInTransaction) return;
        _stack.CancelTransaction();
        PreviewUpdated?.Invoke();
    }

    public void NewProject(ProjectSettings? settings = null)
    {
        _journal = null;
        _projectPath = null;
        _isDirty = false;
        _autosave.ProjectPath = null;
        _autosave.ClearUnsavedScratchAutosaves();
        _stack.Reset(TimelineDocument.CreateDefault(settings));
        _autosave.MarkClean(_stack.PublishedSnapshot.Version);
        StateChanged?.Invoke();
    }

    public void UpdateAssetRuntime(Guid assetId, Func<MediaAsset, MediaAsset> updater)
    {
        if (_stack.UpdateAssetInPlace(assetId, updater) is not null)
        {
            StateChanged?.Invoke();
        }
    }

    public OpenProjectResult OpenProject(string projectPath)
    {
        string full = Path.GetFullPath(projectPath);
        var (doc, bytes, loadedFrom) = ProjectSerializer.LoadProjectWithFallback(full);
        string sha = ProjectSerializer.ComputeSha256Hex(bytes);

        string journalPath = full + ".journal";
        var journal = new CommandJournal(journalPath);
        var replay = journal.ReplayIfMatches(doc, sha);

        _projectPath = full;
        _autosave.ProjectPath = full;
        _autosave.ClearUnsavedScratchAutosaves();
        _stack.Reset(replay.Document);

        if (replay.ReplayedEntries > 0)
        {
            // Persist recovered state atomically and reset journal cleanly.
            ProjectSerializer.SaveProject(full, replay.Document, _paths);
            byte[] savedBytes = ProjectSerializer.SerializeToUtf8Bytes(replay.Document);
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
        return new OpenProjectResult(replay.ReplayedEntries, loadedFrom, replay.Warning);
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
        _autosave.ClearUnsavedScratchAutosaves();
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

        // Discard any stale journal on disk so it cannot replay against an older .nvp;
        // a fresh anchored journal is created on the next SaveProject.
        if (!string.IsNullOrWhiteSpace(originalPath))
        {
            new CommandJournal(originalPath + ".journal").Truncate();
        }
        _journal = null;

        StateChanged?.Invoke();
    }

    private void OnCommandCommitted(TimelineSnapshot snapshot, CommandCommitKind kind, ITimelineCommand? command)
    {
        _isDirty = true;
        if (_journal is not null)
        {
            try
            {
                switch (kind)
                {
                    case CommandCommitKind.Execute when command is not null:
                        _journal.AppendCommand(command);
                        break;
                    case CommandCommitKind.Undo:
                        _journal.AppendUndo();
                        break;
                    case CommandCommitKind.Redo:
                        _journal.AppendRedo();
                        break;
                }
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
        _autosave.ClearUnsavedScratchAutosaves();
        _autosave.Dispose();
    }
}
