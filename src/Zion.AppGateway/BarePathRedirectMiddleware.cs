using Yarp.ReverseProxy;

namespace Zion.AppGateway;

/// <summary>
/// "/shop/app" → 301 "/shop/app/" (query string kept), for routes with RedirectBarePath = true.
/// Angular apps built with --base-href /shop/app/ need the trailing slash.
/// </summary>
public sealed class BarePathRedirectMiddleware(RequestDelegate next, IProxyStateLookup proxyState)
{
    public Task InvokeAsync(HttpContext context)
    {
        // A redirect rule for the bare path was written on purpose, so it wins.
        if (context.GetEndpoint()?.Metadata.GetMetadata<RedirectRule>() is not null)
        {
            return next(context);
        }

        var path = context.Request.Path.Value;
        if (!string.IsNullOrEmpty(path) && !path.EndsWith('/'))
        {
            foreach (var route in proxyState.GetRoutes())
            {
                if (!RouteConventions.IsSet(route.Config, RouteConventions.RedirectBarePath))
                {
                    continue;
                }

                var prefix = RouteConventions.GetPrefix(route.Config);
                if (prefix is not null && string.Equals(path, prefix, StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
                    context.Response.Headers.Location = $"{context.Request.PathBase}{prefix}/{context.Request.QueryString}";
                    return Task.CompletedTask;
                }
            }
        }

        return next(context);
    }
}
