using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Health;

namespace Zion.AppGateway;

/// <summary>A configuration that was read and checked. It may be used only when Problems is empty.</summary>
public sealed record CheckedConfig(
    IReadOnlyList<RouteConfig> Routes,
    IReadOnlyList<ClusterConfig> Clusters,
    IReadOnlyList<RedirectRule> Redirects,
    IReadOnlyList<ApiClient> Clients,
    IReadOnlyList<CorsRule> CorsRules,
    IReadOnlyList<MockResponse> Mocks,
    IReadOnlyList<string> Problems)
{
    public static CheckedConfig Refused(IReadOnlyList<string> problems) => new([], [], [], [], [], [], problems);
}

/// <summary>
/// Reads the routes and clusters and lists everything that is wrong with them, before the gateway
/// uses them. YARP's own checks are included, but it accepts mistakes that only show up later, as a
/// 404, 500 or 502. It also ignores misspelt names, and "RequiresToken" instead of "RequireToken"
/// would leave a route open, so unknown names are refused here.
/// </summary>
public sealed class ConfigChecks(
    IConfigValidator validator, IEnumerable<IProxyConfigFilter> filters, BackendAllowlist allowlist, RedirectChecks redirectChecks)
{
    private static readonly string[] Flags =
    [
        RouteConventions.KeepPrefix, RouteConventions.RedirectBarePath,
        GatewayConfigFilter.RequireTokenKey, GatewayConfigFilter.RequireApiKey,
        GatewayConfigFilter.CacheIgnoreCookiesKey,
    ];

    private static readonly string[] ClusterMetadataKeys =
    [
        ConsecutiveFailuresHealthPolicyOptions.ThresholdMetadataName,
        TransportFailureRateHealthPolicyOptions.FailureRateLimitMetadataName,
    ];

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
            return CheckedConfig.Refused(WrongValues(section, ex));
        }

        // The filters add the environment or the host name, so YARP's checks and the ones for
        // paths look at the filtered routes. A route that already has a problem skips them.
        List<string> problems = [.. GatewaySettingProblems(configuration), .. RemovedValueProblems(configuration), .. SecretReferences.Problems(configuration)];
        var adminHost = configuration[AdminAccess.HostSetting];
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
            if (Passes(RouteProblems(section.GetSection($"Routes:{id}"), route, clusters, adminHost), problems)
                && Filtered(route, (filter, item) => filter.ConfigureRouteAsync(item, clusters.GetValueOrDefault(route.ClusterId ?? ""), default), problems) is { } filtered)
            {
                routes.Add(filtered);
                problems.AddRange(YarpProblems("Route", id, validator.ValidateRouteAsync(filtered)));
                if (IsReserved(filtered.Match.Path))
                {
                    problems.Add($"Route '{id}': '{filtered.Match.Path}' belongs to the gateway itself. Use another path.");
                }
            }
        }

        var redirects = new List<RedirectRule>();
        foreach (var child in configuration.GetSection("Redirects").GetChildren())
        {
            if (Passes(redirectChecks.Problems(child), problems)
                && Filtered(RedirectRule.RouteFor(child), (filter, item) => filter.ConfigureRouteAsync(item, null, default), problems) is { } filtered)
            {
                redirects.Add(RedirectRule.From(child, filtered));
                problems.AddRange(YarpProblems("Redirect", child.Key, validator.ValidateRouteAsync(filtered)));
                if (IsReserved(filtered.Match.Path))
                {
                    problems.Add($"Redirect '{child.Key}': '{filtered.Match.Path}' belongs to the gateway itself. Use another path.");
                }
            }
        }

        var clients = new List<ApiClient>();
        foreach (var child in configuration.GetSection("Clients").GetChildren())
        {
            if (Passes(ApiClientChecks.Problems(child), problems))
            {
                clients.Add(ApiClient.From(child));
            }
        }

        var corsRules = new List<CorsRule>();
        foreach (var child in configuration.GetSection("Cors").GetChildren())
        {
            if (Passes(CorsChecks.Problems(child), problems))
            {
                corsRules.Add(CorsRule.From(child));
            }
        }

        var mocks = new List<MockResponse>();
        foreach (var child in configuration.GetSection("Mocks").GetChildren())
        {
            if (Passes(MockChecks.Problems(child), problems))
            {
                mocks.Add(MockResponse.From(child));
            }
        }

        problems.AddRange(SamePathProblems(routes, redirects));
        problems.AddRange(AffinityKeyProblems(clusters.Values));
        problems.AddRange(LostEnvironments(config.Routes, inUse));
        if (problems.Count == 0)
        {
            // These compare entries with each other, so every single one has to be right first.
            problems.AddRange(RedirectChecks.LoopProblems(routes, redirects));
            problems.AddRange(ApiClientChecks.Problems(clients, routes));
            problems.AddRange(CorsChecks.Problems(corsRules, routes));
            problems.AddRange(MockChecks.Problems(mocks, routes));
        }

        // The checks above saw only the names of secrets, so no problem can show a value.
        var usable = problems.Count == 0 ? config.Routes.Select(route => SecretReferences.Resolve(route, configuration)).ToList() : config.Routes;
        return new CheckedConfig(usable, config.Clusters, redirects, clients, corsRules, mocks, problems.Distinct().ToList());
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

    private static IEnumerable<string> GatewaySettingProblems(IConfiguration configuration)
    {
        var adminHost = configuration[AdminAccess.HostSetting];
        foreach (var child in configuration.GetSection("Gateway:Hosts").GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value) && !IsHost(child.Value, allowWildcard: false))
            {
                yield return $"Gateway:Hosts:{child.Key} is '{child.Value}'. Use only the host name, without https:// or a path.";
            }
            else if (adminHost is not null && SameHost(child.Value, adminHost))
            {
                yield return $"Gateway:Hosts:{child.Key} is '{child.Value}', but Gateway:AdminHost keeps that name for the admin page.";
            }
        }

        // With another value the status page would fail.
        if (configuration["Gateway:ShowTraffic"] is { Length: > 0 } showTraffic && !bool.TryParse(showTraffic, out _))
        {
            yield return $"Gateway:ShowTraffic is '{showTraffic}'. Use 'true' or 'false'.";
        }

        if (configuration["Gateway:ShowDocs"] is { Length: > 0 } showDocs && !bool.TryParse(showDocs, out _))
        {
            yield return $"Gateway:ShowDocs is '{showDocs}'. Use 'true' or 'false'.";
        }

        // Text that isn't a time at all is reported by the filter that uses this setting.
        if (TimeSpan.TryParse(configuration["Gateway:BackendTimeout"], CultureInfo.InvariantCulture, out var timeout)
            && DaysProblem("Gateway:BackendTimeout", timeout) is { } problem)
        {
            yield return problem;
        }
    }

    // An app setting with the real value replaces it, and then nothing is missing.
    private static IEnumerable<string> RemovedValueProblems(IConfiguration configuration) =>
        configuration.AsEnumerable()
            .Where(setting => setting.Value == SecretValues.Placeholder)
            .Select(setting => $"{setting.Key} has no value. The backup doesn't have it, because it may be a secret. Type it in, or add it as an app setting.")
            .Order(StringComparer.OrdinalIgnoreCase);

    // .NET reads "15" as 15 days, so a health check would run once and a request would never time out.
    private static string? DaysProblem(string name, TimeSpan? value) =>
        value is { TotalDays: >= 1 } time
            ? string.Create(CultureInfo.InvariantCulture, $"{name} is {time.TotalDays:0.##} days. Write 15 seconds as '00:00:15'.")
            : null;

    private IEnumerable<string> ClusterProblems(IConfigurationSection section, ClusterConfig cluster)
    {
        var what = $"Cluster '{cluster.ClusterId}'";
        foreach (var problem in SettingProblems(section, typeof(ClusterConfig)))
        {
            yield return $"{what} has {problem}";
        }

        foreach (var problem in ClusterSettingProblems(section, cluster))
        {
            yield return problem;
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

    private static IEnumerable<string> ClusterSettingProblems(IConfigurationSection section, ClusterConfig cluster)
    {
        var what = $"Cluster '{cluster.ClusterId}'";
        (string Name, TimeSpan? Value)[] times =
        [
            ("HealthCheck:Active:Interval", cluster.HealthCheck?.Active?.Interval),
            ("HealthCheck:Active:Timeout", cluster.HealthCheck?.Active?.Timeout),
            ("HealthCheck:Passive:ReactivationPeriod", cluster.HealthCheck?.Passive?.ReactivationPeriod),
            ("HttpRequest:ActivityTimeout", cluster.HttpRequest?.ActivityTimeout),
        ];
        foreach (var (name, value) in times)
        {
            if (DaysProblem(name, value) is { } problem)
            {
                yield return $"{what}: {problem}";
            }
        }

        if (cluster.HealthCheck?.Active?.Path is { Length: > 0 } path && !path.StartsWith('/'))
        {
            yield return $"{what}: the health check path '{path}' must start with '/'.";
        }

        if (cluster.HealthCheck?.Active?.Query is { Length: > 0 } query && !query.StartsWith('?'))
        {
            yield return $"{what}: the health check query '{query}' must start with '?'.";
        }

        // YARP treats a missing Enabled as off, without saying so.
        foreach (var name in new[] { "SessionAffinity", "HealthCheck:Active", "HealthCheck:Passive" })
        {
            var child = section.GetSection(name);
            if (child.Exists() && child.GetSection("Enabled").Value is null)
            {
                yield return $"{what} has settings for {name}, but no Enabled. Set it to 'true' or 'false'.";
            }
        }

        foreach (var (key, value) in cluster.Metadata ?? new Dictionary<string, string>())
        {
            if (!ClusterMetadataKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                yield return $"{what} has an unknown Metadata key '{key}'. Known keys: {string.Join(", ", ClusterMetadataKeys)}.";
            }
            else if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                yield return $"{what}: Metadata '{key}' is '{value}'. Use a number.";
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
        IConfigurationSection section, RouteConfig route, Dictionary<string, ClusterConfig> clusters, string? adminHost)
    {
        var what = $"Route '{route.RouteId}'";
        foreach (var problem in SettingProblems(section, typeof(RouteConfig)))
        {
            yield return $"{what} has {problem}";
        }

        if (string.IsNullOrWhiteSpace(route.ClusterId))
        {
            // A route with a mock response can be there before its backend is.
            if (route.Metadata?.ContainsKey(GatewayConfigFilter.MockKey) != true)
            {
                yield return $"{what} has no ClusterId.";
            }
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
            else if (adminHost is not null && SameHost(host, adminHost))
            {
                yield return $"{what}: '{host}' is only for the admin page (Gateway:AdminHost).";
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
            else if (key.Equals(GatewayConfigFilter.ServiceKey, StringComparison.OrdinalIgnoreCase))
            {
                // The service list sets it, so it isn't in the message about unknown keys.
            }
            else if (key.Equals(GatewayConfigFilter.CorsKey, StringComparison.OrdinalIgnoreCase)
                || key.Equals(GatewayConfigFilter.MockKey, StringComparison.OrdinalIgnoreCase))
            {
                // CorsChecks and MockChecks look for the entry with this name.
            }
            else if (key.Equals(GatewayConfigFilter.CacheSecondsKey, StringComparison.OrdinalIgnoreCase)
                || key.Equals(GatewayConfigFilter.SplitClusterKey, StringComparison.OrdinalIgnoreCase)
                || key.Equals(GatewayConfigFilter.SplitPercentKey, StringComparison.OrdinalIgnoreCase))
            {
                // CacheChecks and SplitChecks look at the value.
            }
            else if (key.Equals(GatewayConfigFilter.OpenApiKey, StringComparison.OrdinalIgnoreCase))
            {
                if (OpenApiProblem(value, route.Match.Path) is { } problem)
                {
                    yield return $"{what} has OpenApi '{value}'. {problem}";
                }
            }
            else if (key.Equals(GatewayConfigFilter.DisabledKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsDisabledValue(value, route.Metadata?.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey)))
                {
                    yield return $"{what}: Metadata 'Disabled' is '{value}'. Use 'true', 'false', 'dev' or 'qa'.";
                }
            }
            else if (!Flags.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                yield return $"{what} has an unknown Metadata key '{key}'. Known keys: Environment, Cors, Mock, CacheSeconds, Disabled, SplitCluster, SplitPercent, OpenApi, {string.Join(", ", Flags)}.";
            }
            else if (!bool.TryParse(value, out _))
            {
                yield return $"{what}: Metadata '{key}' is '{value}'. Use 'true' or 'false'.";
            }
        }

        if (!string.IsNullOrEmpty(route.CorsPolicy))
        {
            yield return $"{what} has a CorsPolicy, which this gateway doesn't use. Add a rule to the section Cors and its name to Metadata as \"Cors\".";
        }

        if (!string.IsNullOrEmpty(route.AuthorizationPolicy) && RouteConventions.IsSet(route, GatewayConfigFilter.RequireTokenKey))
        {
            yield return $"{what} has both RequireToken and AuthorizationPolicy, so RequireToken would be ignored. Use one of them.";
        }

        foreach (var problem in CacheChecks.Problems(route))
        {
            yield return problem;
        }

        foreach (var problem in SplitChecks.Problems(route, clusters))
        {
            yield return problem;
        }
    }

    /// <summary>
    /// Settings that YARP would ignore without a word, at any depth: names that its type doesn't have, such
    /// as "Match:Pth", and a text where a list or an object belongs, such as "Methods": "GET".
    /// </summary>
    private static IEnumerable<string> SettingProblems(IConfigurationSection section, Type type, string path = "")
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

        if (path.Length > 0 && !string.IsNullOrEmpty(section.Value))
        {
            yield return $"the text '{section.Value}' in '{path}', but a list or an object belongs there.";
        }

        foreach (var child in section.GetChildren())
        {
            var childPath = path.Length == 0 ? child.Key : $"{path}:{child.Key}";
            var childType = isCollection
                ? type.GetGenericArguments()[^1]
                : type.GetProperty(child.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.PropertyType;
            if (childType is null)
            {
                yield return $"an unknown setting '{childPath}'.";
                continue;
            }

            foreach (var problem in SettingProblems(child, childType, childPath))
            {
                yield return problem;
            }
        }
    }

    /// <summary>
    /// "dev" is fine on a qa route, because the routes of a service share its Metadata. Any other name would be
    /// a typing mistake that leaves the route on.
    /// </summary>
    private static bool IsDisabledValue(string? value, string? environment) =>
        value is not null && new[] { "true", "false", "dev", "qa", environment }.Contains(value, StringComparer.OrdinalIgnoreCase);

    private static string? OpenApiProblem(string? value, string? routePath)
    {
        if (routePath?.EndsWith(RouteConventions.CatchAllSuffix, StringComparison.OrdinalIgnoreCase) != true)
        {
            return $"That needs a Path that ends with '{RouteConventions.CatchAllSuffix}'.";
        }

        var valid = value is { Length: > 0 }
            && value.StartsWith('/')
            && !value.Contains('?')
            && !value.Contains('#')
            && !value.Contains("..", StringComparison.Ordinal)
            && !value.Contains('{')
            && !value.Contains('}')
            && !value.Contains("//", StringComparison.Ordinal)
            && !value.Any(char.IsWhiteSpace);
        return valid ? null : "Write it like '/swagger/v1/swagger.json'.";
    }

    private static bool SameHost(string? a, string? b) =>
        HostName(a) is { Length: > 0 } first && HostName(b) is { Length: > 0 } second && first.Equals(second, StringComparison.OrdinalIgnoreCase);

    private static string HostName(string? value) => Regex.Replace((value ?? "").Trim(), @":(\d{1,5}|\*)\z", "");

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
    private static IEnumerable<string> SamePathProblems(IReadOnlyList<RouteConfig> routes, IReadOnlyList<RedirectRule> redirects)
    {
        var items = routes
            .Select(route => (Id: route.RouteId, Route: route, IsRedirect: false))
            .Concat(redirects.Select(redirect => (Id: redirect.Id, Route: RedirectRoute(redirect), IsRedirect: true)))
            .ToList();
        foreach (var group in items.GroupBy(item => PathKey(PathOf(item.Route))).Select(group => group.ToList()))
        {
            for (var i = 0; i < group.Count; i++)
            {
                for (var j = i + 1; j < group.Count; j++)
                {
                    if (MatchSameRequests(group[i].Route, group[j].Route))
                    {
                        yield return SamePathMessage(group[i], group[j]);
                    }
                }
            }
        }
    }

    private static RouteConfig RedirectRoute(RedirectRule redirect) => new()
    {
        RouteId = redirect.Id,
        Match = new RouteMatch
        {
            Path = redirect.Path,
            Hosts = redirect.Host is null ? null : [redirect.Host],
        },
    };

    private static string SamePathMessage(
        (string Id, RouteConfig Route, bool IsRedirect) a, (string Id, RouteConfig Route, bool IsRedirect) b)
    {
        var path = PathOf(a.Route);
        if (!a.IsRedirect && !b.IsRedirect)
        {
            return $"Routes '{a.Id}' and '{b.Id}' both match {path}. Change the path, host, method or order of one of them.";
        }

        if (a.IsRedirect && b.IsRedirect)
        {
            return $"Redirects '{a.Id}' and '{b.Id}' both match {path}. Change the path of one of them.";
        }

        var redirect = a.IsRedirect ? a : b;
        var route = a.IsRedirect ? b : a;
        return $"Redirect '{redirect.Id}' and route '{route.Id}' both match {path}. Change the path of one of them.";
    }

    private static IEnumerable<string> AffinityKeyProblems(IEnumerable<ClusterConfig> clusters)
    {
        // ASP.NET Core ignores case when it looks up a cookie.
        var byName = clusters
            .Where(cluster => cluster.SessionAffinity is { Enabled: true, AffinityKeyName.Length: > 0 })
            .GroupBy(cluster => cluster.SessionAffinity!.AffinityKeyName, cluster => cluster.ClusterId, StringComparer.OrdinalIgnoreCase);
        foreach (var ids in byName)
        {
            // With such a name the gateway starts fine, and then every request gets a 502.
            if (!Regex.IsMatch(ids.Key, @"^[A-Za-z0-9_.-]+\z"))
            {
                yield return $"Cluster '{ids.First()}': the AffinityKeyName '{ids.Key}' can't be used as a cookie name. Use only letters, digits, '-', '_' and '.'.";
            }

            if (ids.Count() > 1)
            {
                yield return $"Clusters '{string.Join("', '", ids)}' have the same AffinityKeyName '{ids.Key}', so users would jump between backends. Give each cluster its own, or leave it out.";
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
