using System.Collections.Immutable;

namespace NinjaVideo.Core;

public enum CommandCommitKind
{
    Execute,
    Undo,
    Redo
}

/// <summary>
/// Manages undo/redo history (up to 500 entries), drag transactions, and MVCC snapshot publishing.
/// Must be mutated only on the UI thread; PublishedSnapshot may be read lock-free from any thread.
/// </summary>
public sealed class CommandStack
{
    public const int MaxEntries = 500;

    private readonly List<ITimelineCommand> _undo = new();
    private readonly List<ITimelineCommand> _redo = new();

    private TimelineDocument _document;
    private TimelineSnapshot _published;
    private long _version;

    // Active transaction state
    private string? _txTitle;
    private TimelineDocument? _txBaseDocument;
    private List<ITimelineCommand>? _txCommands;

    public CommandStack(TimelineDocument initialDocument, long initialVersion = 1)
    {
        _document = initialDocument;
        _version = initialVersion;
        _published = new TimelineSnapshot(_version, _document);
    }

    public TimelineDocument Document => _document;
    public TimelineDocument? TransactionBaseDocument => _txBaseDocument;
    public TimelineSnapshot PublishedSnapshot => Volatile.Read(ref _published);
    public long Version => _version;
    public bool IsInTransaction => _txTitle is not null;
    public bool CanUndo => !IsInTransaction && _undo.Count > 0;
    public bool CanRedo => !IsInTransaction && _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;
    public string? UndoTitle => CanUndo ? _undo[^1].Title : null;
    public string? RedoTitle => CanRedo ? _redo[^1].Title : null;

    public event Action<TimelineSnapshot, CommandCommitKind, ITimelineCommand?>? Committed;

    public void Reset(TimelineDocument document, long version = 1)
    {
        _undo.Clear();
        _redo.Clear();
        _txTitle = null;
        _txBaseDocument = null;
        _txCommands = null;
        _document = document;
        _version = version;
        Publish(_document);
    }

    /// <summary>
    /// Updates runtime/probed fields of an asset and publishes a fresh MVCC snapshot
    /// without pushing an entry onto the undo stack.
    /// </summary>
    public TimelineSnapshot? UpdateAssetInPlace(Guid assetId, Func<MediaAsset, MediaAsset> updater)
    {
        int idx = -1;
        for (int i = 0; i < _document.Assets.Length; i++)
        {
            if (_document.Assets[i].Id == assetId) { idx = i; break; }
        }
        if (idx < 0) return null;

        var current = _document.Assets[idx];
        var updated = updater(current);
        if (Equals(current, updated)) return null;

        _document = _document with { Assets = _document.Assets.SetItem(idx, updated) };
        return Publish(_document);
    }

    public TimelineSnapshot Execute(ITimelineCommand command)
    {
        var bound = command.Bind(_document);
        var next = bound.Apply(_document);

        if (IsInTransaction)
        {
            _txCommands!.Add(bound);
            _document = next;
            return Publish(_document);
        }

        PushUndo(bound);
        _redo.Clear();
        _document = next;
        var snap = Publish(_document);
        Committed?.Invoke(snap, CommandCommitKind.Execute, bound);
        return snap;
    }

    /// <summary>
    /// Evaluates <paramref name="command"/> directly against the pre-transaction base document,
    /// replacing pending transaction steps so live drags can move freely without cumulative drift
    /// and still commit as a single undo entry.
    /// </summary>
    public TimelineSnapshot PreviewInTransaction(ITimelineCommand command)
    {
        if (!IsInTransaction)
            throw new InvalidOperationException("No active transaction.");

        var baseDoc = _txBaseDocument!;
        var bound = command.Bind(baseDoc);
        var next = bound.Apply(baseDoc);

        _txCommands!.Clear();
        _txCommands.Add(bound);
        _document = next;
        return Publish(_document);
    }

    public void BeginTransaction(string title)
    {
        if (IsInTransaction)
            throw new InvalidOperationException($"Transaction '{_txTitle}' is already active.");

        _txTitle = title;
        _txBaseDocument = _document;
        _txCommands = new List<ITimelineCommand>();
    }

    public TimelineSnapshot? CommitTransaction()
    {
        if (!IsInTransaction)
            throw new InvalidOperationException("No active transaction to commit.");

        var title = _txTitle!;
        var cmds = _txCommands!;
        _txTitle = null;
        _txBaseDocument = null;
        _txCommands = null;

        if (cmds.Count == 0)
        {
            return null;
        }

        ITimelineCommand committed = cmds.Count == 1
            ? cmds[0]
            : new CompositeCommand(title, cmds.ToImmutableArray());

        PushUndo(committed);
        _redo.Clear();
        var snap = PublishedSnapshot;
        Committed?.Invoke(snap, CommandCommitKind.Execute, committed);
        return snap;
    }

    public TimelineSnapshot CancelTransaction()
    {
        if (!IsInTransaction)
            throw new InvalidOperationException("No active transaction to cancel.");

        var restored = _txBaseDocument!;
        _txTitle = null;
        _txBaseDocument = null;
        _txCommands = null;

        _document = restored;
        return Publish(_document);
    }

    public TimelineSnapshot Undo()
    {
        if (IsInTransaction)
            throw new InvalidOperationException("Cannot undo while a transaction is active.");
        if (_undo.Count == 0)
            throw new InvalidOperationException("Nothing to undo.");

        var cmd = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _document = cmd.Revert(_document);
        _redo.Add(cmd);

        var snap = Publish(_document);
        Committed?.Invoke(snap, CommandCommitKind.Undo, cmd);
        return snap;
    }

    public TimelineSnapshot Redo()
    {
        if (IsInTransaction)
            throw new InvalidOperationException("Cannot redo while a transaction is active.");
        if (_redo.Count == 0)
            throw new InvalidOperationException("Nothing to redo.");

        var cmd = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        var bound = cmd.Bind(_document);
        _document = bound.Apply(_document);
        PushUndo(bound);

        var snap = Publish(_document);
        Committed?.Invoke(snap, CommandCommitKind.Redo, bound);
        return snap;
    }

    private void PushUndo(ITimelineCommand cmd)
    {
        if (_undo.Count >= MaxEntries)
        {
            _undo.RemoveAt(0);
        }
        _undo.Add(cmd);
    }

    private TimelineSnapshot Publish(TimelineDocument doc)
    {
        long nextVersion = Interlocked.Increment(ref _version);
        var snap = new TimelineSnapshot(nextVersion, doc);
        Interlocked.Exchange(ref _published, snap);
        return snap;
    }
}
