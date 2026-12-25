using System.Globalization;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>A request feature: the request goes to this second cluster instead of the one of its route.</summary>
public sealed record SplitChoice(string Cluster, RouteModel Route);

/// <summary>
/// Sends part of a route's traffic to a second cluster, such as a new version (Metadata
/// "SplitCluster" and "SplitPercent"). Every browser gets a group from 0 to 99 in a cookie and stays
/// in it, so a page and its scripts come from the same version, and a higher percentage only adds
/// browsers to the new version. When the second cluster can't be reached, everybody gets the first
/// one (see also FailoverMiddleware).
/// </summary>
public sealed class SplitMiddleware(RequestDelegate next, IProxyStateLookup lookup)
{
    public const string GroupCookie = "gateway-group";

    /// <summary>The route's second cluster and its share, or null when the route has none.</summary>
    public static (string Cluster, int Percent)? SplitOf(RouteConfig route) =>
        route.Metadata?.GetValueOrDefault(GatewayConfigFilter.SplitClusterKey) is { Length: > 0 } cluster
        && int.TryParse(route.Metadata.GetValueOrDefault(GatewayConfigFilter.SplitPercentKey), NumberStyles.None, CultureInfo.InvariantCulture, out var percent)
            ? (cluster, percent)
            : null;

    public Task InvokeAsync(HttpContext context)
    {
        var route = context.GetRouteModel();
        if (SplitOf(route.Config) is { } split
            && GroupOf(context) < split.Percent
            && lookup.TryGetCluster(split.Cluster, out var cluster)
            && cluster.DestinationsState.AllDestinations.Any(IsUsable))
        {
            context.Features.Set(new SplitChoice(cluster.ClusterId, route));

            // With its own route model, because the steps after this one look up the cluster there.
            context.ReassignProxyRequest(new RouteModel(route.Config, cluster, route.Transformer), cluster);
        }

        return next(context);
    }

    private static int GroupOf(HttpContext context)
    {
        if (int.TryParse(context.Request.Cookies[GroupCookie], NumberStyles.None, CultureInfo.InvariantCulture, out var group)
            && group < 100)
        {
            return group;
        }

        group = Random.Shared.Next(100);

        // Added at the last moment, because failover removes the cookies of a failed try.
        context.Response.OnStarting(() =>
        {
            context.Response.Cookies.Append(GroupCookie, group.ToString(CultureInfo.InvariantCulture), new CookieOptions
            {
                Path = "/",
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
                MaxAge = TimeSpan.FromDays(30),
            });
            return Task.CompletedTask;
        });
        return group;
    }

    private static bool IsUsable(DestinationState destination) =>
        destination.Health.Passive != DestinationHealth.Unhealthy && destination.Health.Active != DestinationHealth.Unhealthy;
}
