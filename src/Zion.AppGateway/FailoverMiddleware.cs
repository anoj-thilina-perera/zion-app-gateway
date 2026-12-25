using Microsoft.AspNetCore.Http.Features;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>
/// Sends a request to another backend when the chosen one can't be reached, and marks the failed
/// backend unhealthy, so later requests skip it. Only a failed connection counts: once there is one,
/// the backend may have worked on the request, and sending it again could run it twice.
/// The exception is a GET or DELETE on a connection that breaks. .NET repeats those by itself,
/// and when the backend is gone by then, they end up here too. HTTP allows repeating them.
/// </summary>
public sealed class FailoverMiddleware(RequestDelegate next, IDestinationHealthUpdater health, ILoggerFactory loggerFactory)
{
    private readonly ILogger _logger = loggerFactory.CreateLogger("Gateway.Backends");

    public async Task InvokeAsync(HttpContext context)
    {
        var proxy = context.GetReverseProxyFeature();
        var cluster = context.GetRouteModel().Cluster!;
        var originalKeys = context.Items.Keys.ToHashSet();
        var tried = new List<DestinationState>();
        var split = context.Features.Get<SplitChoice>();

        while (true)
        {
            await next(context);

            var error = context.GetForwarderErrorFeature();
            if (error is null || context.Response.HasStarted)
            {
                return;
            }

            // YARP ties a new user to the backend it picked, even when that backend failed.
            context.Response.Headers.Remove("Set-Cookie");

            var failed = proxy.ProxiedDestination;
            if (!CouldNotConnect(error.Exception)
                || context.RequestAborted.IsCancellationRequested
                || failed is null
                || (cluster.DestinationsState.AllDestinations.Count == 1 && split is null))
            {
                return;
            }

            tried.Add(failed);
            if (proxy.Cluster.Config.HealthCheck?.Passive is { Enabled: true } passive)
            {
                MarkUnhealthy(cluster, failed, passive);
            }

            // Read after marking, because that changes the list. When every backend is unhealthy,
            // YARP lists all of them again, so the last ones are tried too.
            var remaining = cluster.DestinationsState.AvailableDestinations
                .Where(destination => !tried.Contains(destination))
                .ToList();
            if (remaining.Count == 0 && split is null)
            {
                return;
            }

            _logger.LogWarning(
                "Backend '{Backend}' of cluster '{Cluster}' can't be reached, so {Method} {Path} goes to another one ({Reference} {Error})",
                failed.DestinationId,
                cluster.ClusterId,
                context.Request.Method,
                context.Request.Path,
                context.TraceIdentifier,
                error.Exception?.Message.ReplaceLineEndings(" "));

            ResetRequest(context, proxy, remaining, originalKeys);
            if (remaining.Count == 0)
            {
                // The new version is down, so the request goes to the route's own cluster.
                cluster = split!.Route.Cluster!;
                context.ReassignProxyRequest(split.Route, cluster);
                proxy = context.GetReverseProxyFeature();
                context.Features.Set<SplitChoice>(null);
                split = null;
            }
        }
    }

    private void MarkUnhealthy(ClusterState cluster, DestinationState destination, PassiveHealthCheckConfig passive)
    {
        // YARP's own policy looks at the failures of the last minute, so a backend that comes back
        // sooner would be taken out again by its old failures.
        var pause = passive.ReactivationPeriod > TimeSpan.FromMinutes(1) ? passive.ReactivationPeriod.Value : TimeSpan.FromMinutes(1);
        health.SetPassive(cluster, destination, DestinationHealth.Unhealthy, pause);
    }

    private static void ResetRequest(HttpContext context, IReverseProxyFeature proxy, IReadOnlyList<DestinationState> remaining, HashSet<object> originalKeys)
    {
        context.Features.Set<IForwarderErrorFeature>(null);

        // YARP refuses to forward when the status is not 200.
        context.Response.StatusCode = StatusCodes.Status200OK;

        // YARP remembers in Items that the user already has a sticky cookie, and then would not send a new one.
        var addedKeys = context.Items.Keys.Where(key => !originalKeys.Contains(key)).ToArray();
        foreach (var key in addedKeys)
        {
            context.Items.Remove(key);
        }

        proxy.ProxiedDestination = null;
        proxy.AvailableDestinations = remaining;
    }

    /// <summary>True when no connection to the backend could be made.</summary>
    public static bool CouldNotConnect(Exception? exception) => exception switch
    {
        HttpRequestException
        {
            HttpRequestError: HttpRequestError.ConnectionError
                or HttpRequestError.NameResolutionError
                or HttpRequestError.SecureConnectionError,
        } => true,
        // Connecting took too long. A backend that connects and then answers too late has no TimeoutException.
        OperationCanceledException { InnerException: TimeoutException } => true,
        _ => false,
    };
}
