using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>
/// Answers requests on routes with Metadata "Disabled" with 503. Without the route, they would go to the next
/// one that matches, often a UI that answers with a web page.
/// </summary>
public sealed class DisabledMiddleware(RequestDelegate next)
{
    private static readonly byte[] Body = "This service is turned off at the gateway."u8.ToArray();

    public async Task InvokeAsync(HttpContext context)
    {
        var route = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config;
        if (route is null || !RouteConventions.IsDisabled(route))
        {
            await next(context);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength = Body.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.Body.WriteAsync(Body, context.RequestAborted);
        }
    }
}
