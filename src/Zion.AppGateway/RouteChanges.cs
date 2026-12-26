using System.Text.Json;
using System.Text.Json.Nodes;

namespace Zion.AppGateway;

/// <summary>
/// Finds which services, routes and other entries differ between two versions of the route files. The
/// result has only their names, because the values can be hashes of keys or addresses of backends.
/// </summary>
public static class RouteChanges
{
    private const string Setting = "setting";

    /// <summary>The members of these sections are entries. The result is in this order.</summary>
    private static readonly (string Section, string Kind)[] Sections =
    [
        ("Services", "service"),
        ("ReverseProxy:Routes", "route"),
        ("ReverseProxy:Clusters", "cluster"),
        ("Redirects", "redirect"),
        ("Clients", "client"),
        ("Cors", "CORS rule"),
        ("Mocks", "mock"),
    ];

    private static readonly string[] Kinds = [.. Sections.Select(section => section.Kind), Setting];

    // .NET settings ignore upper and lower case in names too.
    private static readonly JsonNodeOptions AnyCase = new() { PropertyNameCaseInsensitive = true };

    private static readonly JsonDocumentOptions WithComments = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static IReadOnlyList<RouteChange> Between(IReadOnlyDictionary<string, byte[]> before, IReadOnlyDictionary<string, byte[]> after) =>
        RouteFiles.AllNames.SelectMany(file => InFile(file, before.GetValueOrDefault(file), after.GetValueOrDefault(file))).ToList();

    private static IReadOnlyList<RouteChange> InFile(string file, byte[]? before, byte[]? after)
    {
        if (before is null ? after is null : after is not null && before.AsSpan().SequenceEqual(after))
        {
            return [];
        }

        try
        {
            var changes = Compare(file, Entries(before), Entries(after));
            return changes.Count > 0 ? changes : [WholeFile(before is null ? "added" : after is null ? "removed" : "layout")];
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // Not valid JSON, or a name is there twice. The version before can be like that, when somebody edited it by hand.
            return [WholeFile("changed")];
        }

        RouteChange WholeFile(string what) => new(file, "file", file, what);
    }

    private static List<RouteChange> Compare(string file, Dictionary<(string, string), Entry> before, Dictionary<(string, string), Entry> after)
    {
        var addedOrChanged = after
            .Where(pair => !before.TryGetValue(pair.Key, out var old) || !JsonNode.DeepEquals(old.Value, pair.Value.Value))
            .Select(pair => ChangeOf(pair.Value, before.ContainsKey(pair.Key) ? "changed" : "added"));
        var removed = before.Where(pair => !after.ContainsKey(pair.Key)).Select(pair => ChangeOf(pair.Value, "removed"));
        return addedOrChanged.Concat(removed).OrderBy(change => Array.IndexOf(Kinds, change.Kind)).ToList();

        RouteChange ChangeOf(Entry entry, string what) => new(file, entry.Kind, entry.Name, what);
    }

    private static Dictionary<(string, string), Entry> Entries(byte[]? file)
    {
        if (file is null)
        {
            return [];
        }

        // Some editors put a byte order mark in front.
        var json = file.AsSpan();
        json = json.StartsWith("\uFEFF"u8) ? json[3..] : json;
        return JsonNode.Parse(json, AnyCase, WithComments) is JsonObject root
            ? EntriesIn(root, "").ToDictionary(entry => (entry.Kind, entry.Name.ToUpperInvariant()))
            : throw new JsonException("The file isn't an object.");
    }

    private static IEnumerable<Entry> EntriesIn(JsonObject section, string prefix)
    {
        foreach (var (key, value) in section)
        {
            var path = prefix + key;
            var kind = Sections.FirstOrDefault(known => known.Section.Equals(path, StringComparison.OrdinalIgnoreCase)).Kind;
            IEnumerable<Entry> entries = value switch
            {
                JsonObject members when kind is not null => members.Select(member => new Entry(kind, member.Key, member.Value)),
                JsonObject proxy when path.Equals("ReverseProxy", StringComparison.OrdinalIgnoreCase) => EntriesIn(proxy, path + ":"),
                _ => [new Entry(Setting, path, value)],
            };
            foreach (var entry in entries)
            {
                yield return entry;
            }
        }
    }

    private sealed record Entry(string Kind, string Name, JsonNode? Value);
}
