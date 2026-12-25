using System.Text.Json;
using Microsoft.Extensions.FileProviders;

namespace Zion.AppGateway;

/// <summary>
/// The route files dev and QA share. A broken file is reported by Problems instead of
/// letting .NET silently empty its values.
/// </summary>
public static class RouteFiles
{
    public static readonly string[] Names = ["routes.dev.json", "routes.qa.json"];

    public static IConfigurationBuilder AddRouteFiles(this IConfigurationBuilder builder)
    {
        foreach (var name in Names)
        {
            // When a changed file is broken, .NET empties its values and throws where nobody sees it.
            // The next change to the other file would then take all its routes offline. The check
            // below reports the problem instead.
            builder.AddJsonFile(source =>
            {
                source.Path = name;
                source.Optional = false;
                source.ReloadOnChange = true;
                source.OnLoadException = context => context.Ignore = true;
            });
        }

        return builder;
    }

    public static IReadOnlyList<string> Problems(IFileProvider files)
    {
        var problems = new List<string>();
        foreach (var name in Names)
        {
            var file = files.GetFileInfo(name);
            if (!file.Exists)
            {
                problems.Add($"{name} is missing.");
                continue;
            }

            try
            {
                using var stream = file.CreateReadStream();
                _ = new ConfigurationBuilder().AddJsonStream(stream).Build();
            }
            catch (FileNotFoundException)
            {
                problems.Add($"{name} is missing.");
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
            }
        }

        return problems;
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
}
