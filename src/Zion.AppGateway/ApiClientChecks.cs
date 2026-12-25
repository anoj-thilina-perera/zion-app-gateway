using System.Globalization;
using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>Finds mistakes in the API clients before the gateway uses them.</summary>
public static class ApiClientChecks
{
    private static readonly string[] KnownSettings = ["Environment", "Routes", "Keys", "RequestsPerMinute", "RequestsPerDay"];
    private static readonly Regex Name = new(@"^[A-Za-z0-9._-]{1,64}\z");
    private static readonly Regex EnvironmentName = new(@"^[A-Za-z0-9][A-Za-z0-9_-]*\z");
    private static readonly Regex Hash = new(@"^[0-9A-Fa-f]{64}\z");

    /// <summary>Problems of one client as it is written in the file.</summary>
    public static IEnumerable<string> Problems(IConfigurationSection section)
    {
        var what = $"Client '{section.Key}'";
        foreach (var child in section.GetChildren())
        {
            if (!KnownSettings.Contains(child.Key, StringComparer.OrdinalIgnoreCase))
            {
                yield return $"{what} has an unknown setting '{child.Key}'. Known settings: {string.Join(", ", KnownSettings)}.";
            }
        }

        // The name is sent to the backend in a header.
        if (!Name.IsMatch(section.Key))
        {
            yield return $"{what}: use only letters, digits, '.', '_' and '-' in the name, at most 64.";
        }

        if (section["Environment"] is { } environment && !EnvironmentName.IsMatch(environment))
        {
            yield return $"{what}: Environment is '{environment}'. Use one word, such as 'dev'.";
        }

        var keys = section.GetSection("Keys");
        if (keys.Value is { Length: > 0 })
        {
            yield return $"{what}: Keys must be a list, such as [ \"...\" ].";
        }
        else if (keys.GetChildren().Any())
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sameKey = false;
            foreach (var key in keys.GetChildren())
            {
                var value = key.Value ?? "";
                if (!Hash.IsMatch(value))
                {
                    yield return $"{what}: Keys:{key.Key} is not a hash. Add the hash that 'new-key' prints, never the key itself.";
                }
                else if (!seen.Add(value))
                {
                    sameKey = true;
                }
            }

            if (sameKey)
            {
                yield return $"{what} has the same key twice.";
            }
        }
        else
        {
            yield return $"{what} has no Keys. Create one with 'dotnet run --project src/Zion.AppGateway -- new-key' and add its hash.";
        }

        var routes = section.GetSection("Routes");
        if (routes.Value is { Length: > 0 })
        {
            yield return $"{what}: Routes must be a list, such as [ \"...\" ].";
        }
        else if (routes.Value is not null && !routes.GetChildren().Any())
        {
            yield return $"{what}: Routes is empty, so it would allow every route. Remove it or name the routes.";
        }

        foreach (var name in new[] { "RequestsPerMinute", "RequestsPerDay" })
        {
            if (section[name] is { } text
                && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
                    || limit is < 1 or > 1_000_000_000))
            {
                yield return $"{what}: {name} is '{text}'. Use a whole number above 0, or remove it for no limit.";
            }
        }
    }

    /// <summary>Problems that show only when all clients and routes are known.</summary>
    public static IEnumerable<string> Problems(IReadOnlyList<ApiClient> clients, IReadOnlyList<RouteConfig> routes)
    {
        for (var i = 0; i < clients.Count; i++)
        {
            for (var j = i + 1; j < clients.Count; j++)
            {
                if (clients[i].KeyHashes.Intersect(clients[j].KeyHashes, StringComparer.OrdinalIgnoreCase).Any())
                {
                    yield return $"Clients '{clients[i].Name}' and '{clients[j].Name}' have the same key. Give each its own.";
                }
            }
        }

        var byId = routes.ToDictionary(route => route.RouteId, StringComparer.OrdinalIgnoreCase);
        foreach (var client in clients)
        {
            foreach (var name in client.Routes)
            {
                if (!byId.TryGetValue(name, out var route))
                {
                    yield return $"Client '{client.Name}' names the route '{name}', which doesn't exist.";
                }
                else if (!RequiresKey(route))
                {
                    yield return $"Client '{client.Name}' names the route '{name}', which doesn't need a key. Add \"RequireApiKey\": \"true\" to it, or remove it here.";
                }
                else if (client.Environment is not null && !SameEnvironment(client, route))
                {
                    yield return $"Client '{client.Name}' is for {client.Environment}, but route '{name}' isn't.";
                }
            }

            if (client.Environment is not null
                && client.Routes.Count == 0
                && !routes.Any(route => RequiresKey(route) && SameEnvironment(client, route)))
            {
                yield return $"Client '{client.Name}' is for {client.Environment}, but no route with RequireApiKey is.";
            }
        }
    }

    private static bool RequiresKey(RouteConfig route) => RouteConventions.IsSet(route, GatewayConfigFilter.RequireApiKey);

    private static bool SameEnvironment(ApiClient client, RouteConfig route) =>
        string.Equals(
            client.Environment,
            route.Metadata?.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey),
            StringComparison.OrdinalIgnoreCase);
}
