using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>
/// Conventions shared by every route, so appsettings only lists paths and backends.
/// A route path of "/shop/api/{**catch-all}" has the prefix "/shop/api".
/// </summary>
public static class RouteConventions
{
    public const string CatchAllSuffix = "/{**catch-all}";

    /// <summary>Route metadata: "true" keeps the prefix on the forwarded path (e.g. a sign-in server under /auth).</summary>
    public const string KeepPrefix = "KeepPrefix";

    /// <summary>Route metadata: "true" sends a 301 from the bare prefix to prefix + "/" (UI routes).</summary>
    public const string RedirectBarePath = "RedirectBarePath";

    public static string? GetPrefix(RouteConfig route)
    {
        var path = route.Match.Path;
        if (string.IsNullOrEmpty(path) || !path.EndsWith(CatchAllSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var prefix = path[..^CatchAllSuffix.Length];
        return prefix.Length > 0 ? prefix : null;
    }

    /// <summary>
    /// The path shared by an app's UI and API: the prefix without its last segment, unless only
    /// the environment segment would remain. The environment counts only when it is in the prefix.
    /// </summary>
    public static string GetAppPath(RouteConfig route, string prefix)
    {
        var trimmed = prefix.TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return prefix;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length <= 1)
        {
            return prefix;
        }

        var environment = route.Metadata?.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey);
        var hasEnvironment = !string.IsNullOrEmpty(environment)
            && trimmed.StartsWith("/" + environment + "/", StringComparison.OrdinalIgnoreCase);

        var keep = segments.Length - 1;
        var required = hasEnvironment ? 1 : 0;
        if (keep <= required)
        {
            return prefix;
        }

        return "/" + string.Join("/", segments.Take(keep));
    }

    /// <summary>Whether Metadata "Disabled" is "true", or the name of the route's own Environment.</summary>
    public static bool IsDisabled(RouteConfig route)
    {
        var disabled = route.Metadata?.GetValueOrDefault(GatewayConfigFilter.DisabledKey);
        return disabled is not null
            && (disabled.Equals("true", StringComparison.OrdinalIgnoreCase)
                || disabled.Equals(route.Metadata!.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey), StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsSet(RouteConfig route, string key) =>
        route.Metadata is not null
        && route.Metadata.TryGetValue(key, out var value)
        && bool.TryParse(value, out var flag)
        && flag;
}
