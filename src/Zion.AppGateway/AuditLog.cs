using System.Globalization;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Zion.AppGateway;

/// <summary>Who published a version or chose another one, and what is different since the one before.</summary>
/// <param name="Before">The version in use until then, or null when nothing was published.</param>
/// <param name="Changes">Null when the version before couldn't be read.</param>
/// <param name="IsDamaged">The record can't be read, so it has only its id and time.</param>
public sealed record AuditEntry(
    string Id,
    DateTimeOffset At,
    string? Action,
    string? Version,
    string? Before,
    string? Who,
    string? Note,
    IReadOnlyList<RouteChange>? Changes,
    bool IsDamaged = false);

/// <param name="HasMore">Whether there are older records.</param>
public sealed record AuditPage(IReadOnlyList<AuditEntry> Entries, bool HasMore);

/// <summary>
/// The records of every change of the version in use. Each is a file of its own that never changes, because
/// several gateways may write at the same time, and appending to one file isn't safe on a network share.
/// </summary>
public sealed class AuditLog(string folder, TimeProvider? time = null)
{
    public const string Published = "published";
    public const string Used = "used";

    private const string Extension = ".json";
    private const string TimeFormat = "yyyyMMdd'T'HHmmssfffffff'Z'";

    /// <summary>The time and a random part, so the names are in the order of time. A ':' isn't allowed on Windows shares.</summary>
    private static readonly Regex Id = new(@"^([0-9]{8}T[0-9]{13}Z)-[0-9a-f]{8}\z");

    private static readonly JsonSerializerOptions ReadableJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // The default also escapes letters such as é and characters such as <.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <returns>The id of the new record.</returns>
    /// <exception cref="IOException">The record can't be written.</exception>
    public string Add(string action, string version, string? before, string who, string? note, IReadOnlyList<RouteChange>? changes)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        var id = $"{now.ToString(TimeFormat, CultureInfo.InvariantCulture)}-{RandomNumberGenerator.GetHexString(8, lowercase: true)}";
        Directory.CreateDirectory(folder);

        // Written under another name first, so nobody reads half a record.
        var temporary = Path.Combine(folder, $"new-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Content(now, action, version, before, who, note, changes), ReadableJson));
            File.Move(temporary, PathOf(id));
        }
        catch when (File.Exists(temporary))
        {
            File.Delete(temporary);
            throw;
        }

        return id;
    }

    /// <summary>Only for a change that didn't happen after all.</summary>
    public void Remove(string id) => File.Delete(PathOf(id));

    /// <summary>The newest records, or the newest of those that are older than another one.</summary>
    /// <param name="olderThan">An id. It is only compared, so any text is safe.</param>
    /// <exception cref="IOException">The folder can't be read.</exception>
    public AuditPage Read(string? olderThan, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        if (!Directory.Exists(folder))
        {
            return new AuditPage([], HasMore: false);
        }

        var ids = Directory.EnumerateFiles(folder, "*" + Extension)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Where(id => Id.IsMatch(id) && (olderThan is null || string.CompareOrdinal(id, olderThan) < 0))
            .OrderDescending(StringComparer.Ordinal)
            .ToList();
        return new AuditPage(ids.Take(count).Select(Entry).OfType<AuditEntry>().ToList(), HasMore: ids.Count > count);
    }

    private string PathOf(string id) => Path.Combine(folder, id + Extension);

    private AuditEntry? Entry(string id)
    {
        try
        {
            var content = JsonSerializer.Deserialize<Content>(File.ReadAllText(PathOf(id)), ReadableJson);
            return content is { At: { } at, Action: not null, Version: not null, Who: not null } && content.Changes?.Any(IsIncomplete) != true
                ? new AuditEntry(id, at, content.Action, content.Version, content.Before, content.Who, content.Note, content.Changes)
                : Damaged(id);
        }
        catch (JsonException)
        {
            return Damaged(id);
        }
        catch (FileNotFoundException)
        {
            // Deleted since the folder was listed.
            return null;
        }
    }

    private static bool IsIncomplete(RouteChange? change) => change is not { File: not null, Kind: not null, Name: not null, What: not null };

    private static AuditEntry Damaged(string id)
    {
        var isTime = DateTimeOffset.TryParseExact(
            Id.Match(id).Groups[1].Value, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at);
        return new AuditEntry(id, isTime ? at : DateTimeOffset.MinValue, null, null, null, null, null, null, IsDamaged: true);
    }

    /// <summary>A record as it is in the file. Everything can be missing, because people can edit files.</summary>
    private sealed record Content(
        DateTimeOffset? At, string? Action, string? Version, string? Before, string? Who, string? Note, IReadOnlyList<RouteChange>? Changes);
}
