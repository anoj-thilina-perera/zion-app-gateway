using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Zion.AppGateway;

/// <summary>
/// Dev and QA share one gateway. Routes in services.json and the route files use the production
/// paths and carry Metadata "Environment" ("dev" or "qa"). This filter decides how a request
/// picks its environment:
/// <list type="bullet">
/// <item>Gateway:Hosts:{env} empty (default): the environment becomes the first path segment,
/// e.g. /dev/shop/app/ and /qa/shop/app/.</item>
/// <item>Gateway:Hosts:{env} set: the route matches that host name and keeps the production path,
/// e.g. https://{dev host}/shop/app/.</item>
/// </list>
/// It also gives every cluster Gateway:BackendTimeout unless the cluster sets its own,
/// turns on passive health checks for every cluster that doesn't set its own,
/// gives every cluster with sticky sessions its own cookie name and a Secure cookie on https,
/// and maps Metadata "RequireToken": "true" to the gateway-token authorization policy and
/// Metadata "Cors" to the gateway CORS policy.
/// </summary>
public sealed class GatewayConfigFilter(IConfiguration configuration) : IProxyConfigFilter
{
    public const string EnvironmentKey = "Environment";

    /// <summary>Route metadata that the gateway sets itself: the name of the service in services.json.</summary>
    public const string ServiceKey = "Service";

    /// <summary>Route metadata: "true" means the route needs a valid token (only with Gateway:Auth set).</summary>
    public const string RequireTokenKey = "RequireToken";

    /// <summary>Route metadata: the name of a rule in the section "Cors".</summary>
    public const string CorsKey = "Cors";

    /// <summary>Route metadata: the name of an entry in the section "Mocks".</summary>
    public const string MockKey = "Mock";

    /// <summary>Route metadata: how many seconds an answer may be kept and given to other requests.</summary>
    public const string CacheSecondsKey = "CacheSeconds";

    /// <summary>Route metadata: "true", or an environment name, answers 503 without removing the route.</summary>
    public const string DisabledKey = "Disabled";

    /// <summary>Route metadata: "true" also uses the cache for requests with cookies.</summary>
    public const string CacheIgnoreCookiesKey = "CacheIgnoreCookies";

    /// <summary>Route metadata: a second cluster that gets part of the traffic, such as a new version.</summary>
    public const string SplitClusterKey = "SplitCluster";

    /// <summary>Route metadata: how many percent of the traffic go to the second cluster.</summary>
    public const string SplitPercentKey = "SplitPercent";

    /// <summary>Route metadata: "true" means the route needs the API key of a client (section "Clients").</summary>
    public const string RequireApiKey = "RequireApiKey";

    /// <summary>Route metadata: the path of the service's OpenAPI JSON below the service's own path.</summary>
    public const string OpenApiKey = "OpenApi";

    public ValueTask<ClusterConfig> ConfigureClusterAsync(ClusterConfig cluster, CancellationToken cancel)
    {
        cluster = EnsurePassiveHealthCheck(cluster);
        cluster = EnsureSessionAffinity(cluster);

        var timeout = configuration.GetValue<TimeSpan?>("Gateway:BackendTimeout");
        if (timeout is null || cluster.HttpRequest?.ActivityTimeout is not null)
        {
            return new(cluster);
        }

        var request = (cluster.HttpRequest ?? ForwarderRequestConfig.Empty) with { ActivityTimeout = timeout };
        return new(cluster with { HttpRequest = request });
    }

    private static ClusterConfig EnsurePassiveHealthCheck(ClusterConfig cluster)
    {
        // Passive checks use real traffic, so idle dev and QA apps are not kept awake.
        if (cluster.HealthCheck?.Passive is not null)
        {
            return cluster;
        }

        var healthCheck = (cluster.HealthCheck ?? new HealthCheckConfig()) with
        {
            Passive = new PassiveHealthCheckConfig { Enabled = true, Policy = "TransportFailureRate" },
        };
        return cluster with { HealthCheck = healthCheck };
    }

    private static ClusterConfig EnsureSessionAffinity(ClusterConfig cluster)
    {
        if (cluster.SessionAffinity is not { Enabled: true } affinity)
        {
            return cluster;
        }

        // Every cluster needs its own cookie. With a shared one, each answer replaces the other
        // cluster's cookie, and users jump between backends.
        var usesHeader = string.Equals(affinity.Policy, "CustomHeader", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(affinity.AffinityKeyName) && !usesHeader)
        {
            affinity = affinity with { AffinityKeyName = "sticky-" + Regex.Replace(cluster.ClusterId, "[^A-Za-z0-9_.-]", "-") };
        }

        // YARP's default never makes the cookie Secure, not even on https.
        var cookie = affinity.Cookie ?? new SessionAffinityCookieConfig();
        cookie = cookie with { SecurePolicy = cookie.SecurePolicy ?? CookieSecurePolicy.SameAsRequest };
        return cluster with { SessionAffinity = affinity with { Cookie = cookie } };
    }

    public ValueTask<RouteConfig> ConfigureRouteAsync(RouteConfig route, ClusterConfig? cluster, CancellationToken cancel)
    {
        route = ApplyTokenPolicy(route);
        route = ApplyCorsPolicy(route);

        if (route.Metadata is null
            || !route.Metadata.TryGetValue(EnvironmentKey, out var environment)
            || string.IsNullOrWhiteSpace(environment)
            || string.IsNullOrEmpty(route.Match.Path))
        {
            return new(route);
        }

        var host = configuration[$"Gateway:Hosts:{environment}"];
        var match = string.IsNullOrWhiteSpace(host)
            ? route.Match with { Path = $"/{environment}{route.Match.Path}" }
            : route.Match with { Hosts = [host] };

        return new(route with { Match = match });
    }

    private static RouteConfig ApplyTokenPolicy(RouteConfig route)
    {
        if (route.AuthorizationPolicy is not null || !RouteConventions.IsSet(route, RequireTokenKey))
        {
            return route;
        }

        return route with { AuthorizationPolicy = TokenAuth.PolicyName };
    }

    private static RouteConfig ApplyCorsPolicy(RouteConfig route)
    {
        if (route.CorsPolicy is not null
            || route.Metadata is null
            || !route.Metadata.TryGetValue(CorsKey, out var rule)
            || string.IsNullOrWhiteSpace(rule))
        {
            return route;
        }

        return route with { CorsPolicy = CorsRules.PolicyName };
    }
}
