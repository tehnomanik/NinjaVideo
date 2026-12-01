using System.Text;
using System.Text.Json;

namespace NinjaVideo.Core;

internal sealed record JournalLine(
    string Kind,
    string? BaseSha256 = null,
    long Seq = 0,
    ITimelineCommand? Command = null);

public readonly record struct JournalReplayResult(
    TimelineDocument Document,
    int ReplayedEntries,
    string? Warning);

/// <summary>
/// Append-only NDJSON command journal with base project SHA-256 verification.
/// Mirrors Execute/Undo/Redo operations and ignores partial trailing lines after a hard kill.
/// Replay failures degrade safely to the base document with a warning.
/// </summary>
public sealed class CommandJournal
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _journalPath;
    private long _seq;
    private string _baseSha256 = string.Empty;

    public CommandJournal(string journalPath)
    {
        _journalPath = Path.GetFullPath(journalPath);
    }

    public string JournalPath => _journalPath;

    public void Reset(string baseProjectSha256)
    {
        _baseSha256 = baseProjectSha256;
        _seq = 0;

        string headerJson = JsonSerializer.Serialize(
            new JournalLine("header", BaseSha256: baseProjectSha256),
            ProjectSerializer.CommandJsonOptions) + "\n";

        AtomicFile.WriteAllTextAtomic(_journalPath, headerJson);
    }

    public void AppendCommand(ITimelineCommand command) =>
        AppendEntry(seq => new JournalLine("cmd", Seq: seq, Command: command));

    public void AppendUndo() =>
        AppendEntry(seq => new JournalLine("undo", Seq: seq));

    public void AppendRedo() =>
        AppendEntry(seq => new JournalLine("redo", Seq: seq));

    public void Truncate()
    {
        if (File.Exists(_journalPath))
        {
            File.Delete(_journalPath);
        }
        _seq = 0;
    }

    /// <summary>
    /// Replays journal entries onto <paramref name="baseDoc"/> if the journal's header
    /// matches <paramref name="baseProjectSha256"/>. Falls back to <paramref name="baseDoc"/> on any replay error.
    /// </summary>
    public JournalReplayResult ReplayIfMatches(
        TimelineDocument baseDoc,
        string baseProjectSha256)
    {
        if (!File.Exists(_journalPath))
            return new JournalReplayResult(baseDoc, 0, null);

        byte[] raw = File.ReadAllBytes(_journalPath);
        string text = Utf8NoBom.GetString(raw);
        string[] lines = text.Split('\n');

        string? headerHash = null;
        var entries = new List<JournalLine>();

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;

            // A partial trailing line without trailing newline may exist after kill -9 mid-write;
            // only accept complete valid JSON lines.
            bool isLastWithoutNewline = (i == lines.Length - 1) && raw.Length > 0 && raw[^1] != (byte)'\n';
            try
            {
                var entry = JsonSerializer.Deserialize<JournalLine>(line, ProjectSerializer.CommandJsonOptions);
                if (entry is null) continue;

                if (entry.Kind == "header")
                {
                    headerHash = entry.BaseSha256;
                }
                else if (entry.Kind is "cmd" or "undo" or "redo")
                {
                    entries.Add(entry);
                }
            }
            catch (JsonException) when (isLastWithoutNewline || i == lines.Length - 1)
            {
                // Truncated trailing line due to hard kill mid-append — ignore safely.
                break;
            }
            catch (JsonException)
            {
                break;
            }
        }

        if (!string.Equals(headerHash, baseProjectSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new JournalReplayResult(baseDoc, 0, null);
        }

        if (entries.Count == 0)
        {
            return new JournalReplayResult(baseDoc, 0, null);
        }

        try
        {
            var current = baseDoc;
            var undo = new List<ITimelineCommand>();
            var redo = new List<ITimelineCommand>();
            int replayed = 0;

            foreach (var entry in entries)
            {
                switch (entry.Kind)
                {
                    case "cmd":
                        if (entry.Command is null)
                            throw new InvalidDataException("Journal 'cmd' entry missing command payload.");
                        var bound = entry.Command.Bind(current);
                        current = bound.Apply(current);
                        if (undo.Count >= CommandStack.MaxEntries)
                            undo.RemoveAt(0);
                        undo.Add(bound);
                        redo.Clear();
                        replayed++;
                        break;

                    case "undo":
                        if (undo.Count == 0)
                            throw new InvalidOperationException("Journal 'undo' entry with empty undo stack.");
                        var toUndo = undo[^1];
                        undo.RemoveAt(undo.Count - 1);
                        current = toUndo.Revert(current);
                        redo.Add(toUndo);
                        replayed++;
                        break;

                    case "redo":
                        if (redo.Count == 0)
                            throw new InvalidOperationException("Journal 'redo' entry with empty redo stack.");
                        var toRedo = redo[^1];
                        redo.RemoveAt(redo.Count - 1);
                        var rebound = toRedo.Bind(current);
                        current = rebound.Apply(current);
                        if (undo.Count >= CommandStack.MaxEntries)
                            undo.RemoveAt(0);
                        undo.Add(rebound);
                        replayed++;
                        break;
                }
            }

            TimelineInvariants.EnsureValid(current);
            return new JournalReplayResult(current, replayed, null);
        }
        catch (Exception ex)
        {
            // Defense in depth: a poisoned journal must never brick project open.
            return new JournalReplayResult(
                baseDoc,
                0,
                $"Journal replay failed ({ex.GetType().Name}: {ex.Message}); opened base project instead.");
        }
    }

    private void AppendEntry(Func<long, JournalLine> buildLine)
    {
        string? dir = Path.GetDirectoryName(_journalPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (!File.Exists(_journalPath))
        {
            Reset(_baseSha256);
        }

        long seq = ++_seq;
        string line = JsonSerializer.Serialize(buildLine(seq), ProjectSerializer.CommandJsonOptions) + "\n";

        byte[] bytes = Utf8NoBom.GetBytes(line);
        using var fs = new FileStream(
            _journalPath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.WriteThrough);
        fs.Write(bytes);
        fs.Flush(flushToDisk: true);
    }
}
