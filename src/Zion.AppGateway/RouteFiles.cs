using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;

namespace Zion.AppGateway;

/// <summary>
/// The route files dev and QA share. A broken file is reported by Problems instead of
/// letting .NET silently empty its values.
/// </summary>
public static class RouteFiles
{
    public static readonly string[] Names = ["routes.dev.json", "routes.qa.json"];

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

    public static IConfigurationBuilder AddRouteFiles(this IConfigurationBuilder builder)
    {
        foreach (var name in Names)
        {
            // When a changed file is broken, .NET empties its values and throws where nobody sees it.
            // The next change to the other file would then take all its routes offline. The check
            // below reports the problem instead.
            builder.Add(new RouteFileSource
            {
                Path = name,
                Optional = false,
                ReloadOnChange = true,
                OnLoadException = context => context.Ignore = true,
            });
        }

        return builder;
    }

    public static IReadOnlyList<string> Problems(IFileProvider files)
    {
        var problems = new List<string>();
        var loaded = new List<(string Name, IConfiguration Config)>();
        foreach (var name in Names)
        {
            var config = Read(files, name, problems);
            if (config is not null)
            {
                loaded.Add((name, config));
            }
        }

        for (var i = 0; i < loaded.Count; i++)
        {
            for (var j = i + 1; j < loaded.Count; j++)
            {
                MergeProblems(loaded[i], loaded[j], problems);
            }
        }

        return problems;
    }

    private static IConfiguration? Read(IFileProvider files, string name, List<string> problems)
    {
        var file = files.GetFileInfo(name);
        if (!file.Exists)
        {
            problems.Add($"{name} is missing.");
            return null;
        }

        try
        {
            using var stream = file.CreateReadStream();
            return new ConfigurationBuilder().AddJsonStream(WithBodiesAsText(stream)).Build();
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
        public override void Load(Stream stream) => base.Load(WithBodiesAsText(stream));
    }
}
