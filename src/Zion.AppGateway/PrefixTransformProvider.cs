using Yarp.ReverseProxy.Transforms;
using Yarp.ReverseProxy.Transforms.Builder;

namespace Zion.AppGateway;

/// <summary>
/// Strips the route prefix, so "/shop/api/x" reaches the backend as "/x".
/// Also tells the backend the prefix (X-Forwarded-Prefix) so it can build links and Swagger URLs.
/// The Host header is the backend's own host name (YARP default), which App Service needs.
/// </summary>
public sealed class PrefixTransformProvider : ITransformProvider
{
    private const string PrefixHeader = "X-Forwarded-Prefix";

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
    }
}
