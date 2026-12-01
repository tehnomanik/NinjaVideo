using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NinjaVideo.Core;

internal sealed class TimeCodeJsonConverter : JsonConverter<TimeCode>
{
    public override TimeCode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return new TimeCode(reader.GetInt64());
    }

    public override void Write(Utf8JsonWriter writer, TimeCode value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value.Flicks);
    }
}

internal sealed class RationalJsonConverter : JsonConverter<Rational>
{
    public override Rational Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected object for Rational.");

        int num = 0, den = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;

            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException("Expected property name.");

            string prop = reader.GetString()!;
            reader.Read();
            if (string.Equals(prop, "num", StringComparison.OrdinalIgnoreCase))
                num = reader.GetInt32();
            else if (string.Equals(prop, "den", StringComparison.OrdinalIgnoreCase))
                den = reader.GetInt32();
            else
                reader.Skip();
        }
        return new Rational(num, den);
    }

    public override void Write(Utf8JsonWriter writer, Rational value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("num", value.Num);
        writer.WriteNumber("den", value.Den);
        writer.WriteEndObject();
    }
}

public sealed record ProjectFileDto(
    int SchemaVersion,
    ProjectSettings Settings,
    ImmutableArray<MediaAsset> Assets,
    ImmutableArray<Track> Tracks,
    ImmutableArray<Clip> Clips,
    ImmutableArray<Transition> Transitions);

public static class ProjectSerializer
{
    public const int CurrentSchemaVersion = 1;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static JsonSerializerOptions CreateOptions(bool indented = true)
    {
        var opts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = indented,
            NewLine = "\n",
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };
        opts.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        opts.Converters.Add(new TimeCodeJsonConverter());
        opts.Converters.Add(new RationalJsonConverter());
        return opts;
    }

    private static readonly JsonSerializerOptions IndentedOptions = CreateOptions(indented: true);
    private static readonly JsonSerializerOptions CompactOptions = CreateOptions(indented: false);

    public static JsonSerializerOptions CommandJsonOptions => CompactOptions;

    public static string SerializeToString(TimelineDocument doc)
    {
        var dto = new ProjectFileDto(
            CurrentSchemaVersion,
            doc.Settings,
            doc.Assets,
            doc.Tracks,
            doc.Clips,
            doc.Transitions);

        return JsonSerializer.Serialize(dto, IndentedOptions) + "\n";
    }

    public static byte[] SerializeToUtf8Bytes(TimelineDocument doc)
    {
        return Utf8NoBom.GetBytes(SerializeToString(doc));
    }

    public static TimelineDocument DeserializeFromUtf8Bytes(ReadOnlySpan<byte> utf8Bytes)
    {
        var dto = JsonSerializer.Deserialize<ProjectFileDto>(utf8Bytes, IndentedOptions)
            ?? throw new InvalidDataException("Project JSON deserialized to null.");

        if (dto.SchemaVersion != CurrentSchemaVersion)
            throw new NotSupportedException($"Unsupported project schemaVersion {dto.SchemaVersion}.");

        var doc = new TimelineDocument(
            dto.Settings,
            dto.Assets.IsDefault ? ImmutableArray<MediaAsset>.Empty : dto.Assets,
            dto.Tracks.IsDefault ? ImmutableArray<Track>.Empty : dto.Tracks,
            dto.Clips.IsDefault ? ImmutableArray<Clip>.Empty : dto.Clips,
            dto.Transitions.IsDefault ? ImmutableArray<Transition>.Empty : dto.Transitions);

        TimelineInvariants.EnsureValid(doc);
        return doc;
    }

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash);
    }

    public static void SaveProject(
        string projectPath,
        TimelineDocument doc,
        AppDataPaths? paths = null,
        string? projectId = null)
    {
        byte[] bytes = SerializeToUtf8Bytes(doc);
        string backupPath = projectPath + ".bak";
        AtomicFile.WriteAllBytesAtomic(projectPath, bytes, backupPath);

        if (paths is not null)
        {
            paths.EnsureDirectoriesExist();
            string id = projectId ?? ComputeSha256Hex(Utf8NoBom.GetBytes(Path.GetFullPath(projectPath)))[..16];
            var manifest = new
            {
                projectPath = Path.GetFullPath(projectPath),
                updatedUtc = DateTime.UtcNow.ToString("O"),
                assets = doc.Assets.Select(a => new { a.Id, a.Fingerprint }).ToArray()
            };
            string manifestJson = JsonSerializer.Serialize(manifest, IndentedOptions) + "\n";
            AtomicFile.WriteAllTextAtomic(paths.GetManifestPath(id), manifestJson);
        }
    }

    public static (TimelineDocument Document, byte[] RawBytes, string LoadedFromPath) LoadProjectWithFallback(string projectPath)
    {
        var candidates = new List<string> { projectPath };

        var fallbacks = new List<FileInfo>();
        string backupPath = projectPath + ".bak";
        if (File.Exists(backupPath))
        {
            fallbacks.Add(new FileInfo(backupPath));
        }

        string? dir = Path.GetDirectoryName(Path.GetFullPath(projectPath));
        string stem = Path.GetFileNameWithoutExtension(projectPath);
        if (dir is not null && Directory.Exists(dir))
        {
            foreach (string autosave in Directory.GetFiles(dir, $"{stem}.autosave-*.nvp"))
            {
                fallbacks.Add(new FileInfo(autosave));
            }
        }

        candidates.AddRange(fallbacks
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => f.FullName));

        Exception? lastError = null;
        foreach (string candidate in candidates)
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                byte[] bytes = File.ReadAllBytes(candidate);
                var doc = DeserializeFromUtf8Bytes(bytes);
                return (doc, bytes, candidate);
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw new InvalidDataException($"Unable to load project '{projectPath}' or any backup/autosave.", lastError);
    }
}
