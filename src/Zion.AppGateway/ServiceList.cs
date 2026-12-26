using System.Text.RegularExpressions;

namespace Zion.AppGateway;

/// <summary>
/// services.json lists every service once, with its address in dev and in QA. This turns it into the
/// routes and clusters that would otherwise be written into both route files, such as dev-shop-api and
/// qa-shop-api. They get the same checks as all others.
/// </summary>
public static partial class ServiceList
{
    public const string FileName = "services.json";

    private const string Section = "Services";

    private static readonly string[] Environments = ["dev", "qa"];
    private static readonly string[] Settings = ["Path", "Backends", "Metadata"];

    /// <summary>The routes and clusters as settings. They are complete only without problems.</summary>
    /// <param name="file">The contents of services.json.</param>
    public static (IDictionary<string, string?> Values, IReadOnlyList<string> Problems) Expand(IConfiguration file)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var problems = file.GetChildren()
            .Where(child => !Is(child.Key, Section))
            .Select(child => $"{FileName} has a section '{child.Key}'. Only '{Section}' belongs there.")
            .ToList();
        var services = file.GetSection(Section);
        if (!string.IsNullOrEmpty(services.Value) || services.GetSection("0").Exists())
        {
            problems.Add($"{FileName} has '{Section}' as a text or a list. Write it like {{ \"shop-api\": {{ ... }} }}, with the name of each service.");
            return (values, problems);
        }

        foreach (var service in services.GetChildren())
        {
            var found = Problems(service).Select(problem => $"Service '{service.Key}' {problem}").ToList();
            problems.AddRange(found);
            if (found.Count == 0)
            {
                Add(service, values);
            }
        }

        return (values, problems);
    }

    private static void Add(IConfigurationSection service, Dictionary<string, string?> values)
    {
        foreach (var backends in service.GetSection("Backends").GetChildren())
        {
            var environment = Environments.First(name => Is(name, backends.Key));
            var id = $"{environment}-{service.Key}";
            var route = $"ReverseProxy:Routes:{id}";
            values[$"{route}:ClusterId"] = id;
            values[$"{route}:Match:Path"] = service["Path"] + RouteConventions.CatchAllSuffix;
            values[$"{route}:Metadata:{GatewayConfigFilter.EnvironmentKey}"] = environment;
            values[$"{route}:Metadata:{GatewayConfigFilter.ServiceKey}"] = service.Key;
            foreach (var setting in service.GetSection("Metadata").GetChildren())
            {
                values[$"{route}:Metadata:{setting.Key}"] = setting.Value;
            }

            var number = 1;
            foreach (var address in Addresses(backends))
            {
                values[$"ReverseProxy:Clusters:{id}:Destinations:d{number++}:Address"] = address;
            }
        }
    }

    private static IEnumerable<string> Problems(IConfigurationSection service)
    {
        if (!NamePattern().IsMatch(service.Key))
        {
            yield return "has a name that can't be used. Use letters, digits, '.', '_' and '-'.";
        }

        foreach (var setting in service.GetChildren().Where(child => !Settings.Any(name => Is(name, child.Key))))
        {
            yield return $"has an unknown setting '{setting.Key}'. Known settings: {string.Join(", ", Settings)}.";
        }

        if (!PathPattern().IsMatch(service["Path"] ?? ""))
        {
            yield return $"has the Path '{service["Path"]}'. Write it like '/shop/api', without a wildcard or a last '/'.";
        }

        var environments = service.GetSection("Backends").GetChildren().ToList();
        if (environments.Count == 0)
        {
            yield return "has no Backends. Write them like { \"dev\": \"https://...\", \"qa\": \"https://...\" }.";
        }

        foreach (var backends in environments)
        {
            if (!Environments.Any(name => Is(name, backends.Key)))
            {
                yield return $"has Backends for '{backends.Key}'. Only {string.Join(" and ", Environments)} are known.";
            }
            else if (Addresses(backends) is not { Count: > 0 } addresses || addresses.Any(string.IsNullOrWhiteSpace))
            {
                yield return $"has no address for '{backends.Key}'. Write one as a text, or several as a list of texts.";
            }
        }

        var metadata = service.GetSection("Metadata");
        if (!string.IsNullOrEmpty(metadata.Value))
        {
            yield return $"has the Metadata '{metadata.Value}'. Write it like {{ \"RequireApiKey\": \"true\" }}.";
        }

        foreach (var key in metadata.GetChildren().Select(child => child.Key))
        {
            if (Is(key, GatewayConfigFilter.EnvironmentKey))
            {
                yield return "has Environment in its Metadata, but that comes from Backends. Remove it.";
            }
            else if (Is(key, GatewayConfigFilter.ServiceKey))
            {
                yield return "has Service in its Metadata, but the gateway sets that itself. Remove it.";
            }
            else if (Is(key, GatewayConfigFilter.SplitClusterKey) || Is(key, GatewayConfigFilter.SplitPercentKey))
            {
                yield return $"has {key} in its Metadata, but dev and QA need different clusters for that. Write its routes in the route files instead.";
            }
        }
    }

    /// <summary>One address as a text, or a list. An object isn't a list, so it has no addresses.</summary>
    private static List<string?> Addresses(IConfigurationSection backends)
    {
        var children = backends.GetChildren().ToList();
        return children.Count == 0 ? [backends.Value]
            : children.All(child => int.TryParse(child.Key, out _)) ? children.Select(child => child.Value).ToList()
            : [];
    }

    private static bool Is(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z0-9._-]+\z")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^(/[^/{}*?#\s]+)+\z")]
    private static partial Regex PathPattern();
}
