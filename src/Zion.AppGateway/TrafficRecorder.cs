using Microsoft.AspNetCore.Http.Features;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>Adds a finished request to the recent requests, to the traffic counts and to the HTTP metric tags.</summary>
public sealed class TrafficRecorder(Traffic traffic, RecentRequests recent, AdminAccess adminAccess)
{
    private const int LongestMethod = 20;

    /// <param name="error">The kind of error, or null when there was none.</param>
    public void Record(HttpContext context, TimeSpan elapsed, string? error)
    {
        var route = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config;
        var answeredBy = AnsweredBy(context);
        if (recent.IsOn && (route is not null || !IsOwnPage(context)))
        {
            recent.Add(RequestOf(context, route, answeredBy, elapsed, error));
        }

        if (route is null)
        {
            return;
        }

        traffic.Add(route.RouteId, answeredBy, context.Response.StatusCode, StaysOpen(context) ? null : elapsed);
        if (context.Features.Get<IHttpMetricsTagsFeature>() is { } metrics)
        {
            metrics.Tags.Add(new("gateway.route", route.RouteId));
            metrics.Tags.Add(new("gateway.answered_by", answeredBy));
        }
    }

    /// <summary>
    /// The admin page asks for its data every 30 seconds, and probes ask for the health check, which would fill
    /// the list. A browser also asks the host name of the page for an icon.
    /// </summary>
    private bool IsOwnPage(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/gateway")
        || context.Request.Path.StartsWithSegments("/healthz")
        || adminAccess.IsAdminHost(context);

    private static RecentRequest RequestOf(HttpContext context, RouteConfig? route, string answeredBy, TimeSpan elapsed, string? error)
    {
        var method = context.Request.Method;
        var redirect = context.GetEndpoint()?.Metadata.GetMetadata<RedirectRule>();
        return new RecentRequest(
            Id: 0,
            At: default,
            // The caller can send any text as the method.
            method.Length > LongestMethod ? method[..LongestMethod] : method,
            PathMask.Hide(context.Request.Path.Value ?? ""),
            context.Response.StatusCode,
            Math.Round(elapsed.TotalMilliseconds, 1),
            route?.RouteId ?? redirect?.Id,
            route?.Metadata?.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey),
            answeredBy,
            context.Features.Get<IReverseProxyFeature>()?.ProxiedDestination?.Model.Config.Address,
            context.Items.TryGetValue(ApiKeyMiddleware.ClientItem, out var client) ? client as string : null,
            error,
            context.TraceIdentifier,
            context.Features.Get<IHttpActivityFeature>()?.Activity.TraceId.ToHexString());
    }

    private static string AnsweredBy(HttpContext context)
    {
        if (context.Items.ContainsKey(CachePolicy.HitItem))
        {
            return "cache";
        }

        var proxy = context.Features.Get<IReverseProxyFeature>();
        if (proxy?.ProxiedDestination is null)
        {
            return context.Response.Headers.ContainsKey(MockResponse.NameHeader) ? "mock" : "gateway";
        }

        return proxy.Cluster.Config.ClusterId;
    }

    private static bool StaysOpen(HttpContext context)
    {
        var contentType = context.Response.ContentType;
        return context.Response.StatusCode == StatusCodes.Status101SwitchingProtocols
            || (contentType is not null && contentType.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase));
    }
}
