using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;

namespace Zion.AppGateway;

/// <summary>
/// The files with the routes: services.json with the services that are the same in dev and QA, and one
/// route file per environment for the rest. A broken file is reported by Problems instead of letting
/// .NET silently empty its values.
/// </summary>
public static class RouteFiles
{
    /// <summary>These have to exist. The service list may be missing.</summary>
    public static readonly string[] Names = ["routes.dev.json", "routes.qa.json"];

    public static readonly string[] AllNames = [ServiceList.FileName, .. Names];

    private static readonly (string Section, string What)[] MergedSections =
    [
        ("ReverseProxy:Routes", "Route"),
        ("ReverseProxy:Clusters", "Cluster"),
        ("Redirects", "Redirect"),
        ("Clients", "Client"),
        ("Cors", "CORS rule"),
        ("Mocks", "Mock"),
    ];

    // The default also escapes letters such as é and characters such as <.
    private static readonly JsonSerializerOptions ReadableJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="stored">The routes from the storage, which then replace the deployed files.</param>
    public static IConfigurationBuilder AddRouteFiles(this IConfigurationBuilder builder, StoredRoutes? stored = null)
    {
        if (stored is not null)
        {
            return builder.Add(stored);
        }

        foreach (var name in AllNames)
        {
            // When a changed file is broken, .NET empties its values and throws where nobody sees it.
            // The next change to the other file would then take all its routes offline. The check
            // below reports the problem instead.
            builder.Add(new RouteFileSource
            {
                Path = name,
                Optional = !Names.Contains(name),
                ReloadOnChange = true,
                OnLoadException = context => context.Ignore = true,
            });
        }

        return builder;
    }

    public static IReadOnlyList<string> Problems(IFileProvider files) =>
        Load(name => files.GetFileInfo(name) is { Exists: true } file ? file.CreateReadStream() : null).Problems;

    /// <summary>Reads all files into one set of values. The values are complete only without problems.</summary>
    /// <param name="open">Opens a file, or returns null when it's missing.</param>
    public static (IDictionary<string, string?> Values, IReadOnlyList<string> Problems) Load(Func<string, Stream?> open)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        var loaded = new List<(string Name, IConfiguration Config)>();
        foreach (var name in AllNames)
        {
            if (Read(open, name, problems) is not { } fileValues)
            {
                continue;
            }

            var file = AsConfiguration(fileValues);
            if (file.GetSection(SecretReferences.Section).Exists())
            {
                problems.Add($"{name} has a section '{SecretReferences.Section}'. Secrets don't belong in a route file. Add them as app settings, such as {SecretReferences.Section}__ShopKey.");
            }

            loaded.Add((name, file));
            foreach (var (key, value) in fileValues)
            {
                values[key] = value;
            }
        }

        for (var i = 0; i < loaded.Count; i++)
        {
            for (var j = i + 1; j < loaded.Count; j++)
            {
                MergeProblems(loaded[i], loaded[j], problems);
            }
        }

        return (values, problems);
    }

    private static IDictionary<string, string?>? Read(Func<string, Stream?> open, string name, List<string> problems)
    {
        try
        {
            using var stream = open(name);
            if (stream is null)
            {
                if (Names.Contains(name))
                {
                    problems.Add($"{name} is missing.");
                }

                return null;
            }

            var values = new ParsedFile(WithBodiesAsText(stream)).Values;
            if (name != ServiceList.FileName)
            {
                return values;
            }

            var services = ServiceList.Expand(AsConfiguration(values));
            problems.AddRange(services.Problems);
            return services.Values;
        }
        catch (FileNotFoundException)
        {
            problems.Add($"{name} is missing.");
            return null;
        }
        catch (Exception ex)
        {
            var json = FindJsonException(ex);
            if (json is not null)
            {
                var message = json.Message;
                var lineNumber = message.IndexOf(" LineNumber:", StringComparison.Ordinal);
                var path = message.IndexOf(" Path:", StringComparison.Ordinal);
                var cut = lineNumber < 0 ? path
                    : path < 0 ? lineNumber
                    : Math.Min(lineNumber, path);
                if (cut >= 0)
                {
                    message = message[..cut];
                }

                problems.Add($"{name} is not valid JSON, line {(json.LineNumber ?? 0) + 1}: {message}");
            }
            else
            {
                problems.Add($"{name} can't be used: {ex.Message}");
            }

            return null;
        }
    }

    private static IConfigurationRoot AsConfiguration(IDictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static void MergeProblems(
        (string Name, IConfiguration Config) first, (string Name, IConfiguration Config) second, List<string> problems)
    {
        foreach (var (section, what) in MergedSections)
        {
            var secondChildren = second.Config.GetSection(section).GetChildren().ToList();
            foreach (var firstChild in first.Config.GetSection(section).GetChildren())
            {
                var secondChild = secondChildren.FirstOrDefault(
                    child => child.Key.Equals(firstChild.Key, StringComparison.OrdinalIgnoreCase));
                if (secondChild is not null && !SameContents(firstChild, secondChild))
                {
                    problems.Add(
                        $"{what} '{firstChild.Key}' is in {first.Name} and in {second.Name}, so one would replace the other. Give each its own name.");
                }
            }
        }
    }

    private static bool SameContents(IConfigurationSection first, IConfigurationSection second)
    {
        var left = Values(first);
        var right = Values(second);
        return left.Count == right.Count
            && left.All(pair => right.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    private static Dictionary<string, string?> Values(IConfigurationSection section) =>
        section.AsEnumerable(makePathsRelative: true)
            .Where(pair => pair.Key.Length > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Lets the Body of a mock response be written as JSON. .NET keeps only texts, so it would
    /// turn the number 1 into "1" and lose which values were lists.
    /// </summary>
    private static MemoryStream WithBodiesAsText(Stream file)
    {
        using var reader = new StreamReader(file);
        var root = JsonNode.Parse(
            reader.ReadToEnd(),
            new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (root is JsonObject && root["Mocks"] is JsonObject mocks)
        {
            foreach (var mock in mocks.Select(pair => pair.Value).OfType<JsonObject>())
            {
                if (mock["Body"] is { } body && body.GetValueKind() != JsonValueKind.String)
                {
                    mock["Body"] = body.ToJsonString(ReadableJson);
                }
            }
        }

        return new MemoryStream(Encoding.UTF8.GetBytes(root?.ToJsonString() ?? "null"));
    }

    private static JsonException? FindJsonException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is JsonException json)
            {
                return json;
            }
        }

        return null;
    }

    private sealed class ParsedFile : JsonConfigurationProvider
    {
        public ParsedFile(Stream json)
            : base(new JsonConfigurationSource()) => Load(json);

        public IDictionary<string, string?> Values => Data;
    }

    private sealed class RouteFileSource : JsonConfigurationSource
    {
        public override IConfigurationProvider Build(IConfigurationBuilder builder)
        {
            EnsureDefaults(builder);
            return new RouteFileProvider(this);
        }
    }

    private sealed class RouteFileProvider(RouteFileSource source) : JsonConfigurationProvider(source)
    {
        public override void Load(Stream stream)
        {
            base.Load(WithBodiesAsText(stream));
            if (Source.Path == ServiceList.FileName)
            {
                Data = ServiceList.Expand(AsConfiguration(Data)).Values;
            }
        }
    }
}
