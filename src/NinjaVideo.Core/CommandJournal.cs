using System.Text;
using System.Text.Json;

namespace NinjaVideo.Core;

internal sealed record JournalLine(
    string Kind,
    string? BaseSha256 = null,
    long Seq = 0,
    ITimelineCommand? Command = null);

/// <summary>
/// Append-only NDJSON command journal with base project SHA-256 verification.
/// Partial trailing lines written before a crash are safely ignored on replay.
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

    public void Append(ITimelineCommand command)
    {
        string? dir = Path.GetDirectoryName(_journalPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (!File.Exists(_journalPath))
        {
            Reset(_baseSha256);
        }

        long seq = ++_seq;
        string line = JsonSerializer.Serialize(
            new JournalLine("cmd", Seq: seq, Command: command),
            ProjectSerializer.CommandJsonOptions) + "\n";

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
    /// matches <paramref name="baseProjectSha256"/>. Returns the resulting document and number of replayed entries.
    /// </summary>
    public (TimelineDocument Document, int ReplayedCount) ReplayIfMatches(
        TimelineDocument baseDoc,
        string baseProjectSha256)
    {
        if (!File.Exists(_journalPath))
            return (baseDoc, 0);

        byte[] raw = File.ReadAllBytes(_journalPath);
        string text = Utf8NoBom.GetString(raw);
        string[] lines = text.Split('\n');

        string? headerHash = null;
        var commands = new List<ITimelineCommand>();

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;

            // A partial trailing line without trailing newline may exist after kill -9 mid-write;
            // only accept complete lines (or valid JSON).
            bool isLastWithoutNewline = (i == lines.Length - 1) && raw.Length > 0 && raw[^1] != (byte)'\n';
            try
            {
                var entry = JsonSerializer.Deserialize<JournalLine>(line, ProjectSerializer.CommandJsonOptions);
                if (entry is null) continue;

                if (entry.Kind == "header")
                {
                    headerHash = entry.BaseSha256;
                }
                else if (entry.Kind == "cmd" && entry.Command is not null)
                {
                    commands.Add(entry.Command);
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
            return (baseDoc, 0);
        }

        var current = baseDoc;
        int replayed = 0;
        foreach (var cmd in commands)
        {
            current = cmd.Apply(current);
            replayed++;
        }

        return (current, replayed);
    }
}
