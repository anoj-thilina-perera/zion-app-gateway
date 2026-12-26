using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Zion.AppGateway;

/// <summary>One published version as a single file, without values that may be secrets.</summary>
/// <param name="Removed">Where values are missing, such as "routes.dev.json: ReverseProxy:Routes:shop:Transforms:0:Set".</param>
public sealed record Backup(string Version, DateTimeOffset CreatedAt, IReadOnlyList<string> Removed, IReadOnlyDictionary<string, byte[]> Files)
{
    private const string Format = "zion-app-gateway-backup";
    private const int FormatVersion = 1;
    private const int MaxBytes = 5 * 1024 * 1024;

    // The default also escapes letters such as é and characters such as <.
    private static readonly JsonWriterOptions Readable = new() { Indented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <exception cref="FormatException">A file isn't valid JSON, so nobody knows which values are secrets.</exception>
    public static Backup Of(string version, IReadOnlyDictionary<string, byte[]> files, DateTimeOffset now)
    {
        var kept = new Dictionary<string, byte[]>();
        var removed = new List<string>();
        foreach (var name in RouteFiles.AllNames.Where(files.ContainsKey))
        {
            try
            {
                var (text, places) = SecretValues.Remove(files[name]);
                kept[name] = WithoutMark(text).ToArray();
                removed.AddRange(places.Select(place => $"{name}: {place}"));
            }
            catch (JsonException)
            {
                throw new FormatException($"There's no backup of version {version}, because its {name} isn't valid JSON.");
            }
        }

        return new Backup(version, now, removed, kept);
    }

    public byte[] ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Readable))
        {
            writer.WriteStartObject();
            writer.WriteString("format", Format);
            writer.WriteNumber("formatVersion", FormatVersion);
            writer.WriteString("version", Version);
            writer.WriteString("createdAt", CreatedAt);
            writer.WriteStartArray("removed");
            foreach (var place in Removed)
            {
                writer.WriteStringValue(place);
            }

            writer.WriteEndArray();
            writer.WriteStartObject("files");
            foreach (var name in RouteFiles.AllNames.Where(Files.ContainsKey))
            {
                writer.WriteString(name, Files[name]);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>Reads a file that may come from anywhere. It checks only the backup, not the routes in it.</summary>
    /// <exception cref="FormatException">It isn't a backup, or it's damaged. The message is for people.</exception>
    public static Backup Read(byte[] json)
    {
        if (json.Length > MaxBytes)
        {
            throw new FormatException("The backup is larger than 5 MB.");
        }

        try
        {
            using var document = JsonDocument.Parse(WithoutMark(json), new JsonDocumentOptions { AllowDuplicateProperties = false });
            return Read(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // The second one is a text with half a character, such as "\ud83d" alone.
            throw NotABackup();
        }
    }

    private static Backup Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || Text(root, "format") != Format
            || !root.TryGetProperty("formatVersion", out var number)
            || number.ValueKind != JsonValueKind.Number
            || !number.TryGetInt32(out var formatVersion))
        {
            throw NotABackup();
        }

        if (formatVersion != FormatVersion)
        {
            throw new FormatException($"This backup has format version {formatVersion}. This gateway reads only version {FormatVersion}.");
        }

        var version = Text(root, "version");
        if (version is null || RouteStore.ParseName(version) != version)
        {
            throw Damaged("version");
        }

        if (!root.TryGetProperty("createdAt", out var time) || time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out var createdAt))
        {
            throw Damaged("createdAt");
        }

        if (!root.TryGetProperty("removed", out var removed)
            || removed.ValueKind != JsonValueKind.Array
            || removed.EnumerateArray().Any(place => place.ValueKind != JsonValueKind.String))
        {
            throw Damaged("removed");
        }

        return new Backup(version, createdAt, [.. removed.EnumerateArray().Select(place => place.GetString()!)], FilesIn(root));
    }

    /// <summary>Only the known names, so nothing in a backup ever becomes the name of a file.</summary>
    private static Dictionary<string, byte[]> FilesIn(JsonElement root)
    {
        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
        {
            throw Damaged("files");
        }

        if (files.EnumerateObject().Any(file => !RouteFiles.AllNames.Contains(file.Name)))
        {
            throw new FormatException($"The backup is damaged: it has other files than {string.Join(", ", RouteFiles.AllNames)}.");
        }

        return RouteFiles.AllNames
            .Where(name => RouteFiles.Names.Contains(name) || files.TryGetProperty(name, out _))
            .ToDictionary(name => name, name => Encoding.UTF8.GetBytes(Text(files, name) ?? throw Damaged(name)));
    }

    private static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static FormatException NotABackup() => new("This file isn't a backup of the gateway.");

    private static FormatException Damaged(string name) => new($"The backup is damaged: '{name}' is missing or wrong.");

    /// <summary>Some editors put a byte order mark in front, which isn't part of the text.</summary>
    private static ReadOnlyMemory<byte> WithoutMark(byte[] text) => text.AsMemory(text.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
}
