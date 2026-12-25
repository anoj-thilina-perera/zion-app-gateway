using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>
/// One entry of "Redirects" in a route file, ready to use: Path and Target already have the
/// environment in front in path mode, and Host is set in host mode.
/// </summary>
public sealed record RedirectRule(string Id, string Path, string? Host, string Target, int Status, bool KeepQuery)
{
    public const int DefaultStatus = StatusCodes.Status302Found;

    /// <summary>The rule as a route, so the filter and the checks for routes work for it too.</summary>
    public static RouteConfig RouteFor(IConfigurationSection section)
    {
        var environment = section["Environment"];
        return new RouteConfig
        {
            RouteId = section.Key,
            Match = new RouteMatch { Path = section["Path"] },
            Metadata = environment is null
                ? null
                : new Dictionary<string, string> { [GatewayConfigFilter.EnvironmentKey] = environment },
        };
    }

    /// <param name="route">The result of RouteFor after the filters, which add the environment or the host.</param>
    public static RedirectRule From(IConfigurationSection section, RouteConfig route)
    {
        // What the filter put in front of the path belongs in front of a target on this gateway too.
        var added = route.Match.Path![..^section["Path"]!.Length];
        var target = section["Target"]!;
        return new RedirectRule(
            section.Key,
            route.Match.Path,
            route.Match.Hosts?.FirstOrDefault(),
            target.StartsWith('/') ? added + target : target,
            section.GetValue("Status", DefaultStatus),
            section.GetValue("KeepQuery", false));
    }

    /// <param name="rest">What the catch-all of the path matched, as ASP.NET Core decodes it.</param>
    public string Location(string? rest, QueryString query)
    {
        var target = Target;
        var fragment = "";
        var hash = target.IndexOf('#');
        if (hash >= 0)
        {
            fragment = target[hash..];
            target = target[..hash];
        }

        // Without trimming, "/old//evil.com" would become "//evil.com", which browsers read as another site.
        var replacement = rest is null
            ? ""
            : new PathString("/" + rest.TrimStart('/')).ToUriComponent()[1..];
        target = target.Replace("{**catch-all}", replacement, StringComparison.OrdinalIgnoreCase);

        if (KeepQuery && query.HasValue)
        {
            var separator = target.Contains('?') ? '&' : '?';
            target = $"{target}{separator}{query.Value!.TrimStart('?')}";
        }

        return target + fragment;
    }
}
