using System.Globalization;
using System.Net;
using System.Text;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>
/// A plain HTML page at /gateway/status: every cluster with each backend's name and health,
/// and every route with the path it answers. Backend addresses are shown only in Development,
/// because the page needs no login. Useful when a 502 leaves you guessing which backend is down.
/// It also shows whether token checks are on and, per route, whether a token is required and set up.
/// It also shows the API key requirement and CORS rule per route and, in Development, the clients and their numbers.
/// It also shows a route's mock response in place of its cluster.
/// It also shows when the configuration in use was loaded and whether the last change was refused.
/// It also shows the cache time per route.
/// It also shows a route's split cluster and its percent.
/// It also shows the traffic of the last 15 minutes.
/// </summary>
public static class StatusPage
{
    public static string Render(IProxyStateLookup lookup, IConfiguration config, IHostEnvironment env, TokenAuth tokenAuth, ConfigState state, IReadOnlyList<RedirectRule> redirects, ApiClients clients, Traffic traffic)
    {
        var clusters = lookup.GetClusters().OrderBy(c => c.ClusterId, StringComparer.OrdinalIgnoreCase).ToList();
        var routes = lookup.GetRoutes().OrderBy(r => r.Config.RouteId, StringComparer.OrdinalIgnoreCase).ToList();

        var html = new StringBuilder();
        html.Append($$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Gateway status</title>
            <style>
              body { font-family: system-ui, sans-serif; margin: 0; padding: 2rem 1.25rem; background: #f6f7f9; color: #1c2430; }
              main { max-width: 60rem; margin: 0 auto; }
              h1 { font-size: 1.35rem; }
              h2 { font-size: 1.05rem; margin-top: 2rem; }
              table { border-collapse: collapse; width: 100%; background: #fff; font-size: .9rem; }
              th, td { text-align: left; padding: .5rem .6rem; border-bottom: 1px solid #e3e7ec; }
              th { background: #eef1f5; font-weight: 600; }
              code { font-size: .85rem; }
              .ok { color: #1a7f4b; } .bad { color: #b3261e; } .unknown { color: #7a6a00; }
              .meta { color: #5b6472; font-size: .88rem; }
              @media (max-width: 600px) { table { font-size: .8rem; } td, th { padding: .4rem .35rem; } }
            </style></head>
            <body><main>
            <h1>Gateway status</h1>
            <p class="meta">Environment: {{WebUtility.HtmlEncode(env.EnvironmentName)}} ·
              Mode: {{Mode(config)}} ·
              Token checks: {{TokenSummary(tokenAuth, routes)}} ·
              Backend timeout: {{config["Gateway:BackendTimeout"] ?? "default"}}</p>
            <!-- Auth: {{(tokenAuth.IsEnabled ? "on" : "off")}} -->
            """);

        if (state.Refused is { } refused)
        {
            html.Append($$"""
                <p class="bad"><strong>The last configuration change was refused</strong> ({{refused.At.UtcDateTime:yyyy-MM-dd HH:mm:ss}} UTC), so the gateway still uses the one from {{state.InUseSince.UtcDateTime:yyyy-MM-dd HH:mm:ss}} UTC. The gateway's log says why.</p>
                """);
            if (env.IsDevelopment())
            {
                html.Append("<ul>");
                foreach (var problem in refused.Problems)
                {
                    html.Append($"<li>{WebUtility.HtmlEncode(problem)}</li>");
                }

                html.Append("</ul>");
            }
        }
        else
        {
            html.Append($$"""
                <p class="meta">Configuration in use since {{state.InUseSince.UtcDateTime:yyyy-MM-dd HH:mm:ss}} UTC.</p>
                """);
        }

        if (state.Routes is { } files)
        {
            var from = files.From switch
            {
                RoutesFrom.Storage => $"version {files.Version}",
                RoutesFrom.Copy => $"the gateway's own copy of version {files.Version}, because it couldn't use the storage when it started",
                _ => "the deployed ones, because nothing was published yet",
            };
            html.Append($"""<p class="meta">Route files: {WebUtility.HtmlEncode(from)}.</p>""");
        }

        html.Append("""
            <h2>Backends</h2>
            <table><thead><tr><th>Cluster</th><th>Backend</th><th>Health</th></tr></thead><tbody>
            """);

        foreach (var cluster in clusters)
        {
            var destinations = cluster.DestinationsState.AllDestinations;
            if (destinations.Count == 0)
            {
                html.Append($$"""
                    <tr><td><code>{{WebUtility.HtmlEncode(cluster.ClusterId)}}</code></td><td colspan="2" class="bad">no destinations configured</td></tr>
                    """);
                continue;
            }

            foreach (var destination in destinations)
            {
                var health = Health(destination.Health).ToString();
                var css = health switch
                {
                    "Healthy" => "ok",
                    "Unhealthy" => "bad",
                    _ => "unknown",
                };
                var backend = env.IsDevelopment()
                    ? $"{destination.DestinationId} ({destination.Model.Config.Address})"
                    : destination.DestinationId;
                html.Append($$"""
                    <tr><td><code>{{WebUtility.HtmlEncode(cluster.ClusterId)}}</code></td>
                    <td><code>{{WebUtility.HtmlEncode(backend)}}</code></td>
                    <td class="{{css}}">{{WebUtility.HtmlEncode(health)}}</td></tr>
                    """);
            }
        }

        html.Append("""
            </tbody></table>

            <h2>Routes</h2>
            <table><thead><tr><th>Route</th><th>Path</th><th>Host</th><th>Cluster</th><th>Token</th><th>API key</th><th>CORS</th><th>Cache</th></tr></thead><tbody>
            """);

        foreach (var route in routes)
        {
            var path = route.Config.Match.Path ?? "";
            var hosts = route.Config.Match.Hosts is { Count: > 0 } ? string.Join(", ", route.Config.Match.Hosts) : "any";
            var policy = route.Config.AuthorizationPolicy;
            var token = policy == TokenAuth.PolicyName
                ? tokenAuth.IsSetUpFor(route.Config)
                    ? """<td class="ok">required</td>"""
                    : """<td class="bad">required, but not set up: always 401</td>"""
                : string.IsNullOrWhiteSpace(policy)
                    ? """<td class="unknown">none</td>"""
                    : $"<td>{WebUtility.HtmlEncode(policy)}</td>";
            var apiKey = !RouteConventions.IsSet(route.Config, GatewayConfigFilter.RequireApiKey)
                ? """<td class="unknown">none</td>"""
                : clients.All.Any(client => client.MayUse(route.Config))
                    ? """<td class="ok">required</td>"""
                    : """<td class="bad">required, but no client may use it: always 401 or 403</td>""";
            var corsRule = route.Config.Metadata?.GetValueOrDefault(GatewayConfigFilter.CorsKey);
            var cors = string.IsNullOrWhiteSpace(corsRule)
                ? """<td class="unknown">none</td>"""
                : $"<td>{WebUtility.HtmlEncode(corsRule)}</td>";
            var mockName = route.Config.Metadata?.GetValueOrDefault(GatewayConfigFilter.MockKey);
            var clusterCell = RouteConventions.IsDisabled(route.Config)
                ? """<td class="bad">turned off</td>"""
                : !string.IsNullOrWhiteSpace(mockName)
                    ? $"<td class=\"unknown\">mock <code>{WebUtility.HtmlEncode(mockName)}</code></td>"
                    : SplitMiddleware.SplitOf(route.Config) is { } split
                        ? $"<td><code>{WebUtility.HtmlEncode(route.Config.ClusterId ?? "")}</code>, {split.Percent.ToString(CultureInfo.InvariantCulture)}% <code>{WebUtility.HtmlEncode(split.Cluster)}</code></td>"
                        : $"<td><code>{WebUtility.HtmlEncode(route.Config.ClusterId ?? "")}</code></td>";
            var cache = string.IsNullOrWhiteSpace(mockName) && CachePolicy.SecondsOf(route.Config) is { } cacheSeconds
                ? $"<td>{cacheSeconds} s</td>"
                : """<td class="unknown">none</td>""";
            html.Append($$"""
                <tr><td><code>{{WebUtility.HtmlEncode(route.Config.RouteId)}}</code></td>
                <td><code>{{WebUtility.HtmlEncode(path)}}</code></td>
                <td>{{WebUtility.HtmlEncode(hosts)}}</td>
                {{clusterCell}}
                {{token}}{{apiKey}}{{cors}}{{cache}}</tr>
                """);
        }

        html.Append("""
            </tbody></table>
            """);

        if (redirects.Count > 0)
        {
            html.Append("""
                <h2>Redirects</h2>
                <table><thead><tr><th>Redirect</th><th>Path</th><th>Host</th><th>Target</th><th>Status</th></tr></thead><tbody>
                """);

            foreach (var rule in redirects.OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase))
            {
                html.Append($$"""
                    <tr><td><code>{{WebUtility.HtmlEncode(rule.Id)}}</code></td>
                    <td><code>{{WebUtility.HtmlEncode(rule.Path)}}</code></td>
                    <td>{{WebUtility.HtmlEncode(rule.Host ?? "any")}}</td>
                    <td><code>{{WebUtility.HtmlEncode(rule.Target)}}</code></td>
                    <td>{{WebUtility.HtmlEncode(rule.Status.ToString())}}</td></tr>
                    """);
            }

            html.Append("""
                </tbody></table>
                """);
        }

        if (config.GetValue("Gateway:ShowTraffic", env.IsDevelopment()))
        {
            html.Append("""
                <h2>Traffic, last 15 minutes</h2>
                """);

            var rows = traffic.Rows();
            if (rows.Count == 0)
            {
                html.Append("""
                    <p class="meta">No requests yet.</p>
                    """);
            }
            else
            {
                html.Append("""
                    <table><thead><tr><th>Route</th><th>Answered by</th><th>Requests</th><th>401/403</th><th>429</th><th>5xx</th><th>p50</th><th>p95</th><th>p99</th></tr></thead><tbody>
                    """);

                foreach (var row in rows)
                {
                    var failed = row.Failed > 0
                        ? $"<td class=\"bad\">{row.Failed}</td>"
                        : $"<td>{row.Failed}</td>";
                    html.Append($$"""
                        <tr><td><code>{{WebUtility.HtmlEncode(row.Route)}}</code></td>
                        <td><code>{{WebUtility.HtmlEncode(row.AnsweredBy)}}</code></td>
                        <td>{{row.Requests}}</td>
                        <td>{{row.Denied}}</td>
                        <td>{{row.Limited}}</td>
                        {{failed}}
                        <td>{{WebUtility.HtmlEncode(Time(row.P50))}}</td>
                        <td>{{WebUtility.HtmlEncode(Time(row.P95))}}</td>
                        <td>{{WebUtility.HtmlEncode(Time(row.P99))}}</td></tr>
                        """);
                }

                html.Append("""
                    </tbody></table>
                    """);
            }
        }

        if (env.IsDevelopment() && clients.All.Count > 0)
        {
            html.Append("""
                <h2>Clients</h2>
                <table><thead><tr><th>Client</th><th>Environment</th><th>Routes</th><th>This minute</th><th>Today</th></tr></thead><tbody>
                """);

            foreach (var client in clients.All.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                var usage = clients.UsageOf(client);
                var environment = client.Environment ?? "any";
                var allowed = client.Routes.Count == 0 ? "all" : string.Join(", ", client.Routes);
                html.Append($$"""
                    <tr><td><code>{{WebUtility.HtmlEncode(client.Name)}}</code></td>
                    <td>{{WebUtility.HtmlEncode(environment)}}</td>
                    <td>{{WebUtility.HtmlEncode(allowed)}}</td>
                    <td>{{Usage(usage.Minute, client.RequestsPerMinute)}}</td>
                    <td>{{Usage(usage.Day, client.RequestsPerDay)}}</td></tr>
                    """);
            }

            html.Append("""
                </tbody></table>
                """);
        }

        html.Append("""
            <p class="meta">Health comes from real requests, and from health checks if a cluster has them. Unknown means there was no request or check yet. An unhealthy backend gets no requests for a minute, or until its health check succeeds, unless no other backend is healthy.</p>
            </main></body></html>
            """);

        return html.ToString();
    }

    private static string Usage(int count, int? limit) =>
        limit is null
            ? count.ToString(CultureInfo.InvariantCulture)
            : $"{count.ToString(CultureInfo.InvariantCulture)} of {limit.Value.ToString(CultureInfo.InvariantCulture)}";

    private static string Time(TimeSpan? time)
    {
        if (time is not { } value)
        {
            return "-";
        }

        var milliseconds = value.TotalMilliseconds;
        if (milliseconds < 1)
        {
            return "<1 ms";
        }

        if (milliseconds < 1000)
        {
            return $"{Math.Round(milliseconds).ToString(CultureInfo.InvariantCulture)} ms";
        }

        if (milliseconds < 10000)
        {
            return $"{value.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s";
        }

        return $"{value.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s";
    }

    internal static DestinationHealth Health(DestinationHealthState health)
    {
        if (health.Active == DestinationHealth.Unhealthy || health.Passive == DestinationHealth.Unhealthy)
        {
            return DestinationHealth.Unhealthy;
        }

        if (health.Active == DestinationHealth.Healthy || health.Passive == DestinationHealth.Healthy)
        {
            return DestinationHealth.Healthy;
        }

        return DestinationHealth.Unknown;
    }

    private static string TokenSummary(TokenAuth tokenAuth, List<RouteModel> routes)
    {
        if (!tokenAuth.IsEnabled)
        {
            return "off";
        }

        var protectedRoutes = routes.Count(r => r.Config.AuthorizationPolicy == TokenAuth.PolicyName);
        return $"on ({protectedRoutes} of {routes.Count} routes)";
    }

    private static string Mode(IConfiguration config)
    {
        var dev = config["Gateway:Hosts:dev"];
        var qa = config["Gateway:Hosts:qa"];
        return string.IsNullOrWhiteSpace(dev) && string.IsNullOrWhiteSpace(qa)
            ? "path (/dev/..., /qa/...)"
            : "host (one host per environment)";
    }
}
