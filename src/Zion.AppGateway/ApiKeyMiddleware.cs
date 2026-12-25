using System.Globalization;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>
/// Checks the API key and the limits on routes with Metadata "RequireApiKey": "true".
/// No key or an unknown key answers 401, a known key on a route it may not use 403,
/// and a request over a limit 429 with Retry-After. Refused requests are not counted.
/// </summary>
public sealed class ApiKeyMiddleware(RequestDelegate next, ApiClients clients)
{
    public const string ClientItem = "Gateway.Client";

    private const string KeyHeader = "X-Api-Key";

    public async Task InvokeAsync(HttpContext context)
    {
        var route = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config;
        if (route is null || !RouteConventions.IsSet(route, GatewayConfigFilter.RequireApiKey))
        {
            await next(context);
            return;
        }

        // Browsers never send a key with a preflight, so the backend answers it.
        if (TokenAuth.IsPreflight(context.Request))
        {
            await next(context);
            return;
        }

        var key = ReadKey(context.Request);
        if (key is null)
        {
            await RefuseAsync(
                context,
                StatusCodes.Status401Unauthorized,
                "This address needs an API key in the X-Api-Key header.",
                challenge: true);
            return;
        }

        var client = clients.Find(key);
        if (client is null)
        {
            await RefuseAsync(context, StatusCodes.Status401Unauthorized, "This API key is not valid.", challenge: true);
            return;
        }

        // Set before the route check, so refused requests are logged with the client too.
        context.Items[ClientItem] = client.Name;
        if (!client.MayUse(route))
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, "This API key can't be used for this address.");
            return;
        }

        if (clients.Count(client) is { } limit)
        {
            // Rounded up, because a client that comes back a moment too early is refused again.
            var seconds = (int)Math.Ceiling(limit.RetryAfter.TotalSeconds);
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            var per = limit.Per == "minute" ? "a minute" : "a day";
            var requests = limit.Requests == 1 ? "1 request" : $"{limit.Requests} requests";
            var wait = seconds == 1 ? "1 second" : $"{seconds} seconds";
            await RefuseAsync(
                context,
                StatusCodes.Status429TooManyRequests,
                $"This API key allows {requests} {per}. Try again in {wait}.");
            return;
        }

        await next(context);
    }

    private static string? ReadKey(HttpRequest request)
    {
        var values = request.Headers[KeyHeader];
        if (values.Count != 1 || string.IsNullOrEmpty(values[0]))
        {
            return null;
        }

        return values[0];
    }

    private static async Task RefuseAsync(HttpContext context, int statusCode, string message, bool challenge = false)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        if (challenge)
        {
            context.Response.Headers["WWW-Authenticate"] = "ApiKey";
        }

        await context.Response.WriteAsync(message, context.RequestAborted);
    }
}
