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

        var totalDestinations = clusters.Sum(c => c.DestinationsState.AllDestinations.Count);
        var healthyDestinations = clusters.Sum(c => c.DestinationsState.AllDestinations.Count(d => Health(d.Health) == DestinationHealth.Healthy));
        var hasUnhealthy = clusters.Any(c => c.DestinationsState.AllDestinations.Any(d => Health(d.Health) == DestinationHealth.Unhealthy));
        var overallCss = totalDestinations == 0 || hasUnhealthy ? "bad" : "ok";
        var overallText = totalDestinations == 0
            ? "No backends configured"
            : $"{healthyDestinations} / {totalDestinations} Backends Healthy";

        var html = new StringBuilder();
        html.Append($$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Gateway status</title>
            <style>
              :root {
                color-scheme: dark;
                --bg: #18191d; --panel: #252830; --panel-hover: #2c303a; --subtle: rgba(255,255,255,.04);
                --border: rgba(255,255,255,.09); --border-strong: rgba(255,255,255,.16);
                --text: #f3f4f6; --muted: #a1a7b3; --accent: #38bdf8;
                --ok: #34d399; --ok-bg: rgba(16,185,129,.14); --ok-bd: rgba(16,185,129,.3);
                --bad: #fb7185; --bad-bg: rgba(244,63,94,.14); --bad-bd: rgba(244,63,94,.3);
                --unk: #fbbf24; --unk-bg: rgba(245,158,11,.14); --unk-bd: rgba(245,158,11,.3);
                --shadow: 0 1px 3px rgba(0,0,0,.28);
              }
              @media (prefers-color-scheme: light) {
                :root {
                  color-scheme: light;
                  --bg: #f3f4f6; --panel: #ffffff; --panel-hover: #f9fafb; --subtle: #f3f4f6;
                  --border: #e5e7eb; --border-strong: #d1d5db;
                  --text: #111827; --muted: #4b5563; --accent: #0284c7;
                  --ok: #047857; --ok-bg: #ecfdf5; --ok-bd: #a7f3d0;
                  --bad: #be123c; --bad-bg: #fff1f2; --bad-bd: #fecdd3;
                  --unk: #b45309; --unk-bg: #fffbeb; --unk-bd: #fde68a;
                  --shadow: 0 1px 2px rgba(17,24,39,.05);
                }
              }
              * { box-sizing: border-box; }
              body { font-family: "Inter", system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; margin: 0; padding: 2rem 1.25rem 3.5rem; background: var(--bg); color: var(--text); font-size: 13.5px; line-height: 1.5; -webkit-font-smoothing: antialiased; }
              main { max-width: 64rem; margin: 0 auto; }
              h1 { font-size: 1.25rem; font-weight: 700; margin: 0; letter-spacing: -.01em; }
              h2 { font-size: .95rem; font-weight: 600; margin: 0; }
              .hero { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 1rem; padding: 1.15rem 1.35rem; background: var(--panel); border: 1px solid var(--border-strong); border-radius: 14px; box-shadow: var(--shadow); margin-bottom: 1rem; }
              .hero-left { display: flex; align-items: center; gap: .85rem; }
              .logo { width: 38px; height: 38px; border-radius: 10px; background: linear-gradient(135deg, #0ea5e9, #4f46e5); display: grid; place-items: center; color: #fff; flex-shrink: 0; box-shadow: 0 4px 12px rgba(37,99,235,.25); }
              .logo svg { width: 20px; height: 20px; }
              .meta-pills { display: flex; flex-wrap: wrap; gap: .5rem; margin-bottom: 1.25rem; }
              .pill { display: inline-flex; align-items: center; gap: 6px; padding: 3px 10px; border-radius: 999px; font-size: 12px; background: var(--panel); border: 1px solid var(--border); color: var(--muted); }
              .pill strong { color: var(--text); font-weight: 600; }
              .pill.ok { background: var(--ok-bg); border-color: var(--ok-bd); color: var(--ok); font-weight: 600; }
              .pill.bad { background: var(--bad-bg); border-color: var(--bad-bd); color: var(--bad); font-weight: 600; }
              .banner { padding: .85rem 1rem; border-radius: 10px; border: 1px solid var(--border); background: var(--panel); margin-bottom: 1rem; font-size: 13px; }
              .banner.bad { border-color: var(--bad-bd); background: var(--bad-bg); color: var(--bad); }
              .table-card { background: var(--panel); border: 1px solid var(--border); border-radius: 14px; overflow: hidden; box-shadow: var(--shadow); margin-bottom: 1.25rem; }
              .table-head { padding: .8rem 1rem; border-bottom: 1px solid var(--border); background: var(--subtle); }
              .table-scroll { overflow-x: auto; }
              table { border-collapse: collapse; width: 100%; min-width: 520px; font-size: 13px; }
              th, td { text-align: left; padding: .65rem .9rem; border-bottom: 1px solid var(--border); vertical-align: middle; }
              th { background: var(--subtle); color: var(--muted); font-size: 11.5px; font-weight: 600; text-transform: uppercase; letter-spacing: .04em; white-space: nowrap; }
              tbody tr:last-child td { border-bottom: 0; }
              tbody tr:hover { background: var(--panel-hover); }
              code { font-family: "JetBrains Mono", ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-size: 12px; }
              .ok { color: var(--ok); font-weight: 500; } .bad { color: var(--bad); font-weight: 500; } .unknown { color: var(--unk); }
              .meta { color: var(--muted); font-size: 12.5px; margin: .25rem 0 0; }
              .dot { width: 7px; height: 7px; border-radius: 50%; display: inline-block; background: currentColor; }
              @media (max-width: 600px) { body { padding: 1rem .75rem 2.5rem; } td, th { padding: .5rem .6rem; } }
            </style></head>
            <body><main>
            <div class="hero">
              <div class="hero-left">
                <div class="logo" aria-hidden="true"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2l8.5 5v10L12 22l-8.5-5V7L12 2z"/><path d="M8.5 9h7l-7 6h7"/></svg></div>
                <div>
                  <h1>Gateway status</h1>
                  <p class="meta">Zion App Gateway live health &amp; routing overview</p>
                </div>
              </div>
              <span class="pill {{overallCss}}"><span class="dot" aria-hidden="true"></span> {{WebUtility.HtmlEncode(overallText)}}</span>
            </div>
            <div class="meta-pills">
              <span class="pill">Environment: <strong>{{WebUtility.HtmlEncode(env.EnvironmentName)}}</strong></span>
              <span class="pill">Mode: <strong>{{Mode(config)}}</strong></span>
              <span class="pill">Token checks: <strong>{{TokenSummary(tokenAuth, routes)}}</strong></span>
              <span class="pill">Backend timeout: <strong>{{config["Gateway:BackendTimeout"] ?? "default"}}</strong></span>
            </div>
            <!-- Auth: {{(tokenAuth.IsEnabled ? "on" : "off")}} -->
            """);

        if (state.Refused is { } refused)
        {
            html.Append($$"""
                <div class="banner bad"><strong>The last configuration change was refused</strong> ({{refused.At.UtcDateTime:yyyy-MM-dd HH:mm:ss}} UTC), so the gateway still uses the one from {{state.InUseSince.UtcDateTime:yyyy-MM-dd HH:mm:ss}} UTC. The gateway's log says why.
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

            html.Append("</div>");
        }
        else
        {
            html.Append($$"""
                <p class="meta" style="margin-bottom:.75rem;">Configuration in use since {{state.InUseSince.UtcDateTime:yyyy-MM-dd HH:mm:ss}} UTC.</p>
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
            html.Append($"""<p class="meta" style="margin-bottom:1rem;">Route files: {WebUtility.HtmlEncode(from)}.</p>""");
        }

        html.Append("""
            <div class="table-card">
            <div class="table-head"><h2>Backends</h2></div>
            <div class="table-scroll">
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
            </tbody></table></div></div>

            <div class="table-card">
            <div class="table-head"><h2>Routes</h2></div>
            <div class="table-scroll">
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
            </tbody></table></div></div>
            """);

        if (redirects.Count > 0)
        {
            html.Append("""
                <div class="table-card">
                <div class="table-head"><h2>Redirects</h2></div>
                <div class="table-scroll">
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
                </tbody></table></div></div>
                """);
        }

        if (config.GetValue("Gateway:ShowTraffic", env.IsDevelopment()))
        {
            var rows = traffic.Rows();
            if (rows.Count == 0)
            {
                html.Append("""
                    <div class="banner"><h2>Traffic, last 15 minutes</h2><p class="meta">No requests yet.</p></div>
                    """);
            }
            else
            {
                html.Append("""
                    <div class="table-card">
                    <div class="table-head"><h2>Traffic, last 15 minutes</h2></div>
                    <div class="table-scroll">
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
                    </tbody></table></div></div>
                    """);
            }
        }

        if (env.IsDevelopment() && clients.All.Count > 0)
        {
            html.Append("""
                <div class="table-card">
                <div class="table-head"><h2>Clients</h2></div>
                <div class="table-scroll">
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
                </tbody></table></div></div>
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
