using System.Reflection;
using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>A configuration that was read and checked. It may be used only when Problems is empty.</summary>
public sealed record CheckedConfig(
    IReadOnlyList<RouteConfig> Routes, IReadOnlyList<ClusterConfig> Clusters, IReadOnlyList<string> Problems);

/// <summary>
/// Reads the routes and clusters and lists everything that is wrong with them, before the gateway
/// uses them. YARP's own checks are included, but it accepts mistakes that only show up later, as a
/// 404, 500 or 502. It also ignores misspelt names, and "RequiresToken" instead of "RequireToken"
/// would leave a route open, so unknown names are refused here.
/// </summary>
public sealed class ConfigChecks(IConfigValidator validator, IEnumerable<IProxyConfigFilter> filters, BackendAllowlist allowlist)
{
    private static readonly string[] Flags =
        [RouteConventions.KeepPrefix, RouteConventions.RedirectBarePath, GatewayConfigFilter.RequireTokenKey];

    /// <param name="configuration">The whole configuration, not only its ReverseProxy section.</param>
    /// <param name="inUse">The routes in use now, or an empty list at startup.</param>
    public CheckedConfig Read(IConfiguration configuration, IReadOnlyList<RouteConfig> inUse)
    {
        var section = configuration.GetSection("ReverseProxy");
        IProxyConfig config;
        try
        {
            config = Load(section);
        }
        catch (Exception ex)
        {
            return new CheckedConfig([], [], WrongValues(section, ex));
        }

        // The filters add the environment or the host name, so YARP's checks and the ones for
        // paths look at the filtered routes. A route that already has a problem skips them.
        var problems = GatewayHostProblems(configuration).ToList();
        var clusters = config.Clusters.ToDictionary(c => c.ClusterId, StringComparer.OrdinalIgnoreCase);
        foreach (var cluster in config.Clusters)
        {
            var id = cluster.ClusterId;
            if (Passes(ClusterProblems(section.GetSection($"Clusters:{id}"), cluster), problems)
                && Filtered(cluster, (filter, item) => filter.ConfigureClusterAsync(item, default), problems) is { } filtered)
            {
                clusters[id] = filtered;
                problems.AddRange(YarpProblems("Cluster", id, validator.ValidateClusterAsync(filtered)));
            }
        }

        var routes = new List<RouteConfig>();
        foreach (var route in config.Routes)
        {
            var id = route.RouteId;
            if (Passes(RouteProblems(section.GetSection($"Routes:{id}"), route, clusters), problems)
                && Filtered(route, (filter, item) => filter.ConfigureRouteAsync(item, clusters[route.ClusterId!], default), problems) is { } filtered)
            {
                routes.Add(filtered);
                problems.AddRange(YarpProblems("Route", id, validator.ValidateRouteAsync(filtered)));
                if (IsReserved(filtered.Match.Path))
                {
                    problems.Add($"Route '{id}': '{filtered.Match.Path}' belongs to the gateway itself. Use another path.");
                }
            }
        }

        problems.AddRange(SamePathProblems(routes));
        problems.AddRange(LostEnvironments(config.Routes, inUse));
        return new CheckedConfig(config.Routes, config.Clusters, problems.Distinct().ToList());
    }

    /// <summary>YARP's reader is internal, so a small throwaway container gives access to it.</summary>
    private static IProxyConfig Load(IConfiguration section)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddReverseProxy().LoadFromConfig(section);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IProxyConfigProvider>().GetConfig();
    }

    // YARP says what is wrong with a value but not where, so each route and cluster is read on its own.
    private static IReadOnlyList<string> WrongValues(IConfiguration section, Exception error)
    {
        var problems = new List<string>();
        foreach (var (list, what) in new[] { ("Clusters", "Cluster"), ("Routes", "Route") })
        {
            foreach (var child in section.GetSection(list).GetChildren())
            {
                var values = child.AsEnumerable(makePathsRelative: true)
                    .Where(pair => pair.Key.Length > 0)
                    .Select(pair => KeyValuePair.Create($"{list}:{child.Key}:{pair.Key}", pair.Value));
                try
                {
                    Load(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
                }
                catch (Exception ex)
                {
                    problems.Add($"{what} '{child.Key}': {ex.Message}");
                }
            }
        }

        return problems.Count > 0 ? problems : [error.Message];
    }

    private static bool Passes(IEnumerable<string> found, List<string> problems)
    {
        var before = problems.Count;
        problems.AddRange(found);
        return problems.Count == before;
    }

    private T? Filtered<T>(T item, Func<IProxyConfigFilter, T, ValueTask<T>> apply, List<string> problems)
        where T : class
    {
        try
        {
            foreach (var filter in filters)
            {
                item = apply(filter, item).AsTask().GetAwaiter().GetResult();
            }

            return item;
        }
        catch (Exception ex)
        {
            problems.Add(ex.Message);
            return null;
        }
    }

    private static IEnumerable<string> YarpProblems(string what, string id, ValueTask<IList<Exception>> errors) =>
        errors.AsTask().GetAwaiter().GetResult()
            .Select(error => error.Message.Contains($"'{id}'", StringComparison.Ordinal)
                ? error.Message
                : $"{what} '{id}': {error.Message}");

    private static IEnumerable<string> GatewayHostProblems(IConfiguration configuration) =>
        configuration.GetSection("Gateway:Hosts").GetChildren()
            .Where(child => !string.IsNullOrWhiteSpace(child.Value) && !IsHost(child.Value, allowWildcard: false))
            .Select(child => $"Gateway:Hosts:{child.Key} is '{child.Value}'. Use only the host name, without https:// or a path.");

    private IEnumerable<string> ClusterProblems(IConfigurationSection section, ClusterConfig cluster)
    {
        var what = $"Cluster '{cluster.ClusterId}'";
        foreach (var name in UnknownNames(section, typeof(ClusterConfig)))
        {
            yield return $"{what} has an unknown setting '{name}'.";
        }

        if (cluster.Destinations is not { Count: > 0 })
        {
            yield return $"{what} has no backends. Add one under Destinations.";
        }

        // The gateway sends requests to all of these, so each one has to be allowed.
        var addresses = new List<(string What, string Address)>();
        foreach (var (id, destination) in cluster.Destinations ?? new Dictionary<string, DestinationConfig>())
        {
            addresses.Add(($"{what}, backend '{id}'", destination.Address));
            if (destination.Health is not null)
            {
                addresses.Add(($"{what}, backend '{id}' (Health)", destination.Health));
            }
        }

        if (cluster.HttpClient?.WebProxy?.Address is { } proxy)
        {
            addresses.Add(($"{what} (WebProxy)", proxy.OriginalString));
        }

        foreach (var (place, address) in addresses)
        {
            if (AddressProblem(address) is { } problem)
            {
                yield return $"{place}: {problem}";
            }
        }
    }

    private string? AddressProblem(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return "the address is missing.";
        }

        var isWeb = Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        if (isWeb ? uri!.UserInfo.Length > 0 : address.Contains('@'))
        {
            // Not shown, because these messages end up in the log.
            return "the address contains a user name or password. Remove it.";
        }

        if (!isWeb)
        {
            return $"'{address}' is not a web address. Start it with https:// or http://.";
        }

        return address.AsSpan().ContainsAny('?', '#')
            ? $"'{address}' must not contain '?' or '#'."
            : allowlist.Problem(uri!);
    }

    private static IEnumerable<string> RouteProblems(
        IConfigurationSection section, RouteConfig route, Dictionary<string, ClusterConfig> clusters)
    {
        var what = $"Route '{route.RouteId}'";
        foreach (var name in UnknownNames(section, typeof(RouteConfig)))
        {
            yield return $"{what} has an unknown setting '{name}'.";
        }

        if (string.IsNullOrWhiteSpace(route.ClusterId))
        {
            yield return $"{what} has no ClusterId.";
        }
        else if (!clusters.ContainsKey(route.ClusterId))
        {
            yield return $"{what} uses cluster '{route.ClusterId}', which doesn't exist.";
        }

        if (route.Match.Path is { Length: > 0 } path)
        {
            if (!path.StartsWith('/'))
            {
                yield return $"{what}: the path '{path}' must start with '/'.";
            }

            if (Regex.Replace(path, @"\{[^}]*\}", "").Contains('*'))
            {
                yield return $"{what}: '*' in '{path}' is not a wildcard here. End the path with '{RouteConventions.CatchAllSuffix}'.";
            }

            if (path.Contains("{*", StringComparison.Ordinal)
                && !path.EndsWith(RouteConventions.CatchAllSuffix, StringComparison.OrdinalIgnoreCase)
                && route.Transforms is not { Count: > 0 }
                && !RouteConventions.IsSet(route, RouteConventions.KeepPrefix))
            {
                yield return $"{what}: end the path '{path}' with '{RouteConventions.CatchAllSuffix}'. With another name the gateway doesn't strip the prefix.";
            }
        }

        foreach (var host in route.Match.Hosts ?? [])
        {
            if (!IsHost(host, allowWildcard: true))
            {
                yield return $"{what}: '{host}' is not a host name. Leave out https:// and the path.";
            }
        }

        foreach (var (key, value) in route.Metadata ?? new Dictionary<string, string>())
        {
            if (key.Equals(GatewayConfigFilter.EnvironmentKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!Regex.IsMatch(value ?? "", @"^[A-Za-z0-9][A-Za-z0-9_-]*\z"))
                {
                    yield return $"{what}: Metadata 'Environment' is '{value}'. Use one word, such as 'dev'.";
                }
            }
            else if (!Flags.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                yield return $"{what} has an unknown Metadata key '{key}'. Known keys: Environment, {string.Join(", ", Flags)}.";
            }
            else if (!bool.TryParse(value, out _))
            {
                yield return $"{what}: Metadata '{key}' is '{value}'. Use 'true' or 'false'.";
            }
        }

        if (!string.IsNullOrEmpty(route.AuthorizationPolicy) && RouteConventions.IsSet(route, GatewayConfigFilter.RequireTokenKey))
        {
            yield return $"{what} has both RequireToken and AuthorizationPolicy, so RequireToken would be ignored. Use one of them.";
        }
    }

    /// <summary>Names in the section that YARP's type doesn't have, at any depth, such as "Match:Pth".</summary>
    private static IEnumerable<string> UnknownNames(IConfigurationSection section, Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        var isYarpType = !type.IsEnum && type.Namespace?.StartsWith("Yarp.ReverseProxy", StringComparison.Ordinal) == true;
        var isCollection = type.IsGenericType
            && (type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)
                || type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));
        if (!isYarpType && !isCollection)
        {
            yield break;
        }

        foreach (var child in section.GetChildren())
        {
            var childType = isCollection
                ? type.GetGenericArguments()[^1]
                : type.GetProperty(child.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.PropertyType;
            if (childType is null)
            {
                yield return child.Key;
                continue;
            }

            foreach (var name in UnknownNames(child, childType))
            {
                yield return $"{child.Key}:{name}";
            }
        }
    }

    private static bool IsHost(string value, bool allowWildcard)
    {
        var host = Regex.Replace(value, @":(\d{1,5}|\*)\z", "");
        if (allowWildcard && host.StartsWith('*'))
        {
            return host == "*" || (host.StartsWith("*.", StringComparison.Ordinal) && IsHost(host[2..], allowWildcard: false));
        }

        return Uri.CheckHostName(host) != UriHostNameType.Unknown;
    }

    private static bool IsReserved(string? path) =>
        path?.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() is "healthz" or "gateway";

    // Two routes for the same requests start fine, and then every one of those requests gets a 500.
    private static IEnumerable<string> SamePathProblems(IEnumerable<RouteConfig> routes)
    {
        foreach (var group in routes.GroupBy(route => PathKey(PathOf(route))).Select(group => group.ToList()))
        {
            for (var i = 0; i < group.Count; i++)
            {
                for (var j = i + 1; j < group.Count; j++)
                {
                    if (MatchSameRequests(group[i], group[j]))
                    {
                        yield return $"Routes '{group[i].RouteId}' and '{group[j].RouteId}' both match {PathOf(group[i])}. Change the path, host, method or order of one of them.";
                    }
                }
            }
        }
    }

    // YARP matches every path when a route has only hosts.
    private static string PathOf(RouteConfig route) =>
        string.IsNullOrEmpty(route.Match.Path) ? RouteConventions.CatchAllSuffix : route.Match.Path;

    /// <summary>The path without parameter names, because "/x/{id}" and "/x/{name}" match the same requests.</summary>
    private static string PathKey(string path) =>
        Regex.Replace(path, @"\{(\*?)\*?[^:}]*", "{$1").TrimEnd('/').ToLowerInvariant();

    // Header and query matches are left out: they can overlap, but often don't.
    private static bool MatchSameRequests(RouteConfig a, RouteConfig b) =>
        (a.Order ?? 0) == (b.Order ?? 0)
        && Overlap(a.Match.Hosts, b.Match.Hosts)
        && Overlap(a.Match.Methods, b.Match.Methods)
        && a.Match.Headers is not { Count: > 0 } && b.Match.Headers is not { Count: > 0 }
        && a.Match.QueryParameters is not { Count: > 0 } && b.Match.QueryParameters is not { Count: > 0 };

    // A route that names a host or method wins over one that doesn't, so only two of a kind overlap.
    private static bool Overlap(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        a is { Count: > 0 } && b is { Count: > 0 }
            ? a.Intersect(b, StringComparer.OrdinalIgnoreCase).Any()
            : a is not { Count: > 0 } && b is not { Count: > 0 };

    private static IEnumerable<string> LostEnvironments(IEnumerable<RouteConfig> routes, IEnumerable<RouteConfig> inUse) =>
        inUse.Select(EnvironmentOf)
            .Except(routes.Select(EnvironmentOf), StringComparer.OrdinalIgnoreCase)
            .Where(environment => !string.IsNullOrWhiteSpace(environment))
            .Select(environment => $"All routes of environment '{environment}' are gone. If that is right, restart the gateway to use the change.");

    private static string? EnvironmentOf(RouteConfig route) =>
        route.Metadata?.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey);
}
