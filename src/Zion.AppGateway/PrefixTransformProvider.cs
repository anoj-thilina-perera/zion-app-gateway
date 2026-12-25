using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace Zion.AppGateway;

/// <summary>
/// Strips the route prefix, so "/shop/api/x" reaches the backend as "/x".
/// Also tells the backend the prefix (X-Forwarded-Prefix) so it can build links and Swagger URLs.
/// The Host header is the backend's own host name (YARP default), which App Service needs.
/// On the way back, redirects and cookie paths are moved under the prefix (see ResponseRewriter).
/// </summary>
public sealed class PrefixTransformProvider : ITransformProvider
{
    private const string PrefixHeader = "X-Forwarded-Prefix";
    private const string UserIdHeader = "X-User-Id";
    private const string ClientHeader = "X-Gateway-Client";
    private const string ApiKeyHeader = "X-Api-Key";

    public void ValidateRoute(TransformRouteValidationContext context) { }

    public void ValidateCluster(TransformClusterValidationContext context) { }

    public void Apply(TransformBuilderContext context)
    {
        // Replace YARP's default X-Forwarded-* set. Its Prefix transform would overwrite
        // ours with an empty value, because the prefix is stripped from the path, not PathBase.
        context.UseDefaultForwarders = false;
        context.AddXForwardedFor();
        context.AddXForwardedProto();
        context.AddXForwardedHost();

        // The client must never choose who it is. X-User-Id is always dropped from the incoming
        // request; when a token was checked and accepted, it is set from the token.
        context.AddRequestTransform(tc =>
        {
            tc.ProxyRequest.Headers.Remove(UserIdHeader);
            if (tc.HttpContext.User.Identity?.IsAuthenticated == true)
            {
                var userId = tc.HttpContext.User.FindFirst("sub")?.Value
                    ?? tc.HttpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
                if (!string.IsNullOrEmpty(userId))
                {
                    tc.ProxyRequest.Headers.TryAddWithoutValidation(UserIdHeader, userId);
                }
            }

            return ValueTask.CompletedTask;
        });

        // Who called is known only from a checked API key and never from outside.
        // X-Api-Key belongs to the backend on other routes, so it is dropped only where the gateway checks it.
        var requiresKey = RouteConventions.IsSet(context.Route, GatewayConfigFilter.RequireApiKey);
        context.AddRequestTransform(tc =>
        {
            tc.ProxyRequest.Headers.Remove(ClientHeader);
            if (tc.HttpContext.Items.TryGetValue(ApiKeyMiddleware.ClientItem, out var value) && value is string client)
            {
                tc.ProxyRequest.Headers.TryAddWithoutValidation(ClientHeader, client);
            }

            if (requiresKey)
            {
                tc.ProxyRequest.Headers.Remove(ApiKeyHeader);
            }

            return ValueTask.CompletedTask;
        });

        if (string.Equals(context.Route.CorsPolicy, CorsRules.PolicyName, StringComparison.Ordinal))
        {
            context.AddResponseTransform(tc =>
            {
                // Two values make the browser refuse the answer, and a backend that allows every page
                // would undo the rule. ASP.NET Core adds the gateway's own headers when the response starts.
                var headers = tc.HttpContext.Response.Headers;
                var corsHeaders = headers.Keys
                    .Where(name => name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var name in corsHeaders)
                {
                    headers.Remove(name);
                }

                return ValueTask.CompletedTask;
            });
        }

        if (CachePolicy.SecondsOf(context.Route) is not null)
        {
            context.AddResponseTransform(tc =>
            {
                CachePolicy.OnBackendHeaders(tc.HttpContext);
                return ValueTask.CompletedTask;
            });
        }

        var prefix = RouteConventions.GetPrefix(context.Route);
        if (prefix is null || RouteConventions.IsSet(context.Route, RouteConventions.KeepPrefix))
        {
            context.AddRequestTransform(tc =>
            {
                tc.ProxyRequest.Headers.Remove(PrefixHeader);
                return ValueTask.CompletedTask;
            });
            return;
        }

        context.AddPathRemovePrefix(prefix);
        context.AddRequestTransform(tc =>
        {
            tc.ProxyRequest.Headers.Remove(PrefixHeader);
            tc.ProxyRequest.Headers.TryAddWithoutValidation(PrefixHeader, prefix);
            return ValueTask.CompletedTask;
        });

        // A backend that doesn't know about the prefix redirects to "/login" and sets cookies on "/".
        // Rewrite both so links and sign-in work, and dev and QA stop overwriting each other's cookies.
        var appPath = RouteConventions.GetAppPath(context.Route, prefix);
        context.AddResponseTransform(tc =>
        {
            // The cluster of this request, because a split route has two.
            var backends = tc.HttpContext.GetReverseProxyFeature().Cluster.Config.Destinations?.Values.Select(d => d.Address) ?? [];
            var rewriter = new ResponseRewriter(prefix, appPath, backends);

            // YARP runs response transforms after it has copied the backend's headers onto the
            // response (HeadersCopied), so that is the header set to change.
            var headers = tc.HttpContext.Response.Headers;
            if (headers.TryGetValue("Location", out var location) && location.Count > 0)
            {
                var rewritten = rewriter.RewriteLocation(
                    location.ToString(),
                    tc.HttpContext.Request.Host,
                    path =>
                    {
                        // Resolved here, not in the constructor: IProxyStateLookup depends on the
                        // transforms, so injecting it earlier would be a circular dependency.
                        var lookup = tc.HttpContext.RequestServices.GetRequiredService<IProxyStateLookup>();
                        return lookup.GetRoutes().Any(route =>
                        {
                            var routePrefix = RouteConventions.GetPrefix(route.Config);
                            return routePrefix is not null && ResponseRewriter.IsUnder(path, routePrefix);
                        });
                    });
                if (rewritten is not null)
                {
                    headers.Location = rewritten;
                }
            }

            if (headers.TryGetValue("Set-Cookie", out var cookies) && cookies.Count > 0)
            {
                headers.SetCookie = cookies
                    .Where(c => c is not null)
                    .Select(c => rewriter.RewriteCookie(c!))
                    .ToArray();
            }

            return ValueTask.CompletedTask;
        });
    }
}
