using Microsoft.AspNetCore.Http.Features;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>Adds a finished request to the traffic counts and to the HTTP metric tags.</summary>
public static class TrafficRecorder
{
    public static void Record(HttpContext context, Traffic traffic, TimeSpan elapsed)
    {
        var route = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config;
        if (route is null)
        {
            return;
        }

        var answeredBy = AnsweredBy(context);
        traffic.Add(route.RouteId, answeredBy, context.Response.StatusCode, StaysOpen(context) ? null : elapsed);
        if (context.Features.Get<IHttpMetricsTagsFeature>() is { } metrics)
        {
            metrics.Tags.Add(new("gateway.route", route.RouteId));
            metrics.Tags.Add(new("gateway.answered_by", answeredBy));
        }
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
