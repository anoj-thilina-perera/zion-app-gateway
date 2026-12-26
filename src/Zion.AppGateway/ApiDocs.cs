using Scalar.AspNetCore;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>
/// The docs page at /gateway/docs, made with Scalar. Every route with Metadata "OpenApi" that is
/// not turned off or mocked is one document. Off outside Development unless Gateway:ShowDocs is true.
/// </summary>
public static class ApiDocs
{
    public const string Path = "/gateway/docs";

    public static bool IsEnabled(IConfiguration configuration, IHostEnvironment environment) =>
        configuration.GetValue("Gateway:ShowDocs", environment.IsDevelopment());

    public static void Map(WebApplication app, IConfiguration configuration, IHostEnvironment environment)
    {
        if (!IsEnabled(configuration, environment))
        {
            return;
        }

        app.MapScalarApiReference(Path, (options, http) =>
        {
            options.Title = "Gateway API docs";
            options.DefaultFonts = false;
            options.Telemetry = false;
            options.Agent = new ScalarAgentOptions { Disabled = true };
            options.Mcp = new ScalarMcpOptions { Disabled = true };
            options.ShowDeveloperTools = DeveloperToolsVisibility.Never;
            options.HideClientButton = true;
            options.HideOpenInAiLinks = true;
            options.ProxyUrl = null;
            options.BundleUrl = null;
            var docs = Documents(http.RequestServices.GetRequiredService<IProxyStateLookup>(), http);
            for (var i = 0; i < docs.Count; i++)
            {
                var (id, url) = docs[i];
                options.AddDocument(id, id, url, i == 0);
            }
        });

        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments(Path))
            {
                await next(context);
                return;
            }

            context.Response.OnStarting(() =>
            {
                Protect(context.Response.Headers);
                return Task.CompletedTask;
            });
            var isPage = context.Request.Path == Path || context.Request.Path == Path + "/";
            if (isPage && Documents(context.RequestServices.GetRequiredService<IProxyStateLookup>(), context).Count == 0)
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.WriteAsync(NoDocuments);
                return;
            }

            await next(context);
        });
    }

    /// <summary>The documents for this request's host name: one per route that has an OpenApi path.</summary>
    public static IReadOnlyList<(string Id, string Url)> Documents(IProxyStateLookup lookup, HttpContext http)
    {
        var docs = new List<(string Id, string Url)>();
        foreach (var model in lookup.GetRoutes().OrderBy(route => route.Config.RouteId, StringComparer.OrdinalIgnoreCase))
        {
            var route = model.Config;
            var openApi = route.Metadata?.GetValueOrDefault(GatewayConfigFilter.OpenApiKey);
            if (string.IsNullOrEmpty(openApi)
                || RouteConventions.IsDisabled(route)
                || !string.IsNullOrWhiteSpace(route.Metadata?.GetValueOrDefault(GatewayConfigFilter.MockKey))
                || !HostMatches(route.Match.Hosts, http))
            {
                continue;
            }

            if (PublicPath(route) is { } path)
            {
                docs.Add((route.RouteId, path + openApi));
            }
        }

        return docs;
    }

    /// <summary>Where the service is on the gateway, such as "/dev/shop/api". Empty when it has a host name to itself.</summary>
    public static string? PublicPath(RouteConfig route) =>
        route.Match.Path is { } path && path.EndsWith(RouteConventions.CatchAllSuffix, StringComparison.OrdinalIgnoreCase)
            ? path[..^RouteConventions.CatchAllSuffix.Length]
            : null;

    private static bool HostMatches(IReadOnlyList<string>? hosts, HttpContext http)
    {
        if (hosts is null or { Count: 0 })
        {
            return true;
        }

        var requestHost = http.Request.Host.Host;
        var requestPort = http.Request.Host.Port ?? (http.Request.IsHttps ? 443 : 80);
        foreach (var pattern in hosts)
        {
            var value = pattern.Trim();
            var colon = value.LastIndexOf(':');
            var name = colon >= 0 ? value[..colon] : value;
            if (colon >= 0)
            {
                var port = value[(colon + 1)..];
                if (port != "*" && (!int.TryParse(port, out var wanted) || wanted != requestPort))
                {
                    continue;
                }
            }

            if (name == "*"
                || name.Equals(requestHost, StringComparison.OrdinalIgnoreCase)
                || (name.StartsWith("*.", StringComparison.Ordinal) && requestHost.EndsWith(name[1..], StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static void Protect(IHeaderDictionary headers)
    {
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; "
            + "img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; base-uri 'none'; "
            + "frame-ancestors 'none'; form-action 'self'";
    }

    private const string NoDocuments = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Gateway API docs</title>
        <style>
          body { font-family: system-ui, sans-serif; margin: 0; padding: 3rem 1.5rem; background: #f6f7f9; color: #1c2430; }
          main { max-width: 40rem; margin: 0 auto; background: #fff; border: 1px solid #dde1e6; border-radius: 8px; padding: 1.5rem 1.75rem; }
          h1 { font-size: 1.25rem; margin-top: 0; }
          code { font-size: .85rem; color: #5b6472; word-break: break-word; }
          p { line-height: 1.5; }
          a { color: #0b63c5; }
        </style></head>
        <body><main>
          <h1>Gateway API docs</h1>
          <p>No API documents yet. Add <code>"OpenApi": "/swagger/v1/swagger.json"</code> to the Metadata of a service in services.json or to a route in a route file.</p>
          <p>Write it like <code>"/swagger/v1/swagger.json"</code>: the path below the service's own path where its OpenAPI JSON is served. The route needs the catch-all path.</p>
          <p><a href="/gateway/status">Gateway status</a></p>
        </main></body></html>
        """;
}
