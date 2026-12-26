using System.Diagnostics;
using System.Net;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.WebUtilities;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.Model;
using Zion.AppGateway;

if (args is ["new-key"])
{
    var key = ApiKey.Create();
    Console.WriteLine($"Key (give it to the client, it is not stored anywhere): {key}");
    Console.WriteLine($"Hash (goes into Keys in the route file, or into {AdminAccess.KeysSetting}): {ApiKey.Hash(key)}");
    return;
}

var builder = WebApplication.CreateBuilder(args);

// One gateway for dev and QA: each environment's routes are in its own file. The files come with the
// deployment, or from a folder with published versions when Gateway:RoutesFolder is set.
// Environment variables and command-line arguments are added again afterwards,
// so App Service app settings still override values from these files.
var storedRoutes = StoredRoutes.From(builder.Configuration, builder.Environment);
builder.Configuration
    .AddRouteFiles(storedRoutes)
    .AddEnvironmentVariables()
    .AddCommandLine(args);

// Upload limit. Kestrel's default is 30 MB, which is too small for file uploads.
var maxBodyMb = builder.Configuration.GetValue<long?>("Gateway:MaxRequestBodyMB") ?? 100;
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxBodyMb * 1024 * 1024);

// App Service terminates TLS and calls the app over HTTP. Read X-Forwarded-For/Proto from
// its front end so the client IP and "https" are passed on to the backends.
// Outside App Service only the proxies in Gateway:TrustedProxies are believed, so a client
// cannot fake its IP before IP rules, rate limits or Cloudflare are added.
var trustedProxies = TrustedProxyPolicy.From(builder.Configuration, builder.Environment);

// ASPNETCORE_FORWARDEDHEADERS_ENABLED would read them once more, and believe one sender too many.
builder.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.None);

// Settings are checked here, so a mistake stops the gateway at startup instead of failing every request.
var tokenAuth = TokenAuth.From(builder.Configuration, builder.Environment);
tokenAuth.AddTo(builder.Services);

var adminAccess = AdminAccess.From(builder.Configuration, builder.Environment);

var allowlist = BackendAllowlist.From(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(allowlist);

// Request counts and times live in the memory of this instance, so a restart starts at zero.
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton<ApiClients>();
builder.Services.AddSingleton<Traffic>();
builder.Services.AddSingleton(RecentRequests.From(builder.Configuration, TimeProvider.System));
builder.Services.AddSingleton<TrafficRecorder>();
builder.Services.AddCors();
builder.Services.AddSingleton<CorsRules>();
builder.Services.AddSingleton<ICorsPolicyProvider>(sp => sp.GetRequiredService<CorsRules>());
builder.Services.AddSingleton<MockResponses>();
builder.Services.AddSingleton(adminAccess);
builder.Services.AddSingleton<AdminData>();

// Copies live in the memory of this instance, at most 100 MB together (ASP.NET Core's default).
builder.Services.AddOutputCache(o =>
{
    o.AddBasePolicy(policy => policy.AddPolicy<CachePolicy>(), excludeDefaultPolicy: true);
    o.MaximumBodySize = 10 * 1024 * 1024;

    // A backend may treat /a and /A as two addresses.
    o.UseCaseSensitivePaths = true;
});

// Routes and clusters are checked before they are used. A bad change to a route file is refused,
// and the gateway keeps running with the last good configuration.
builder.Services.AddSingleton(RedirectChecks.From(builder.Configuration));
builder.Services.AddSingleton<RedirectEndpoints>();
builder.Services.AddSingleton<ConfigChecks>();
if (storedRoutes is not null)
{
    builder.Services.AddSingleton(storedRoutes);
    builder.Services.AddSingleton(sp => new RoutePublisher(
        storedRoutes,
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ConfigChecks>(),
        () => sp.GetRequiredService<CheckedConfigProvider>().GetConfig().Routes));
    builder.Services.AddHostedService<StoredRoutesWatcher>();
}

builder.Services.AddSingleton<CheckedConfigProvider>();
builder.Services.AddSingleton<IProxyConfigProvider>(sp => sp.GetRequiredService<CheckedConfigProvider>());
builder.Services.AddSingleton<IConfigChangeListener>(sp => sp.GetRequiredService<CheckedConfigProvider>());

builder.Services.AddReverseProxy()
    .AddConfigFilter<GatewayConfigFilter>()
    .AddTransforms<PrefixTransformProvider>()
    // Checked again when connecting, because a normal looking name can point to an internal address.
    .ConfigureHttpClient((_, handler) => handler.ConnectCallback = allowlist.ConnectAsync);

// The default needs 10 requests a minute, which dev and QA rarely get.
builder.Services.Configure<TransportFailureRateHealthPolicyOptions>(o => o.MinimalTotalCountThreshold = 1);

// Application Insights, only when the connection string is set (App Service app setting).
if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
{
    builder.Services.AddOpenTelemetry().UseAzureMonitor();
}

var app = builder.Build();

if (RouteCommands.Has(args))
{
    Environment.ExitCode = RouteCommands.Run(args, storedRoutes, app.Configuration, app.Services.GetRequiredService<ConfigChecks>(), Console.Out);
    return;
}

// Reads the first configuration. When it is bad, the gateway stops here and lists every problem.
app.Services.GetRequiredService<CheckedConfigProvider>();

trustedProxies.UseIn(app);

// One line per request: method, path, status and duration, plus the error when there was one.
var requestLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Gateway.Requests");
var recorder = app.Services.GetRequiredService<TrafficRecorder>();
app.Use(async (context, next) =>
{
    // The query string can carry tokens and personal data, so it is kept out of the log
    // line and out of the trace, which Azure Monitor would otherwise send in full.
    context.Features.Get<IHttpActivityFeature>()?.Activity.SetTag("url.query", null);

    var started = Stopwatch.GetTimestamp();
    try
    {
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // The client left, so there is nobody to answer.
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = 499;
        }

        Log(LogLevel.Information, "", nameof(ForwarderError.RequestCanceled));
        return;
    }
    catch (Exception ex)
    {
        var crash = $" ({context.TraceIdentifier} {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")})";
        if (context.Response.HasStarted)
        {
            // Cut the connection, so the client doesn't take half an answer for a whole one.
            Log(LogLevel.Error, crash, ex.GetType().Name, ex);
            throw;
        }

        context.Response.Clear();
        context.Response.StatusCode = (ex as BadHttpRequestException)?.StatusCode ?? StatusCodes.Status500InternalServerError;
        await WriteErrorPageAsync(context, ex, app.Environment);
        Log(LogLevel.Error, crash, ex.GetType().Name, ex);
        return;
    }

    var error = context.Features.Get<IForwarderErrorFeature>();
    var failed = error is not null && error.Error != ForwarderError.None;
    if (failed && !context.Response.HasStarted)
    {
        await WriteErrorPageAsync(context, error!.Exception, app.Environment);
    }

    Log(
        failed ? LogLevel.Warning : LogLevel.Information,
        failed ? $" ({context.TraceIdentifier} {error!.Error}: {error.Exception?.Message})" : "",
        failed ? error!.Error.ToString() : null);

    void Log(LogLevel level, string detail, string? kind, Exception? exception = null)
    {
        var client = context.Items.TryGetValue(ApiKeyMiddleware.ClientItem, out var value) && value is string name
            ? $" [client {name}]"
            : "";
        var elapsed = Stopwatch.GetElapsedTime(started);
        requestLog.Log(
            level,
            exception,
            "{Method} {Path} -> {Status} in {Elapsed} ms{Client}{Source}{Error}",
            context.Request.Method,
            context.Request.Path,
            context.Response.StatusCode,
            Math.Round(elapsed.TotalMilliseconds),
            client,
            context.Items.ContainsKey(CachePolicy.HitItem) ? " [cache]"
                : context.Features.Get<SplitChoice>() is { } split ? $" [split {split.Cluster}]"
                : "",
            detail);
        recorder.Record(context, elapsed, kind);
    }
});

// Inside the log and before a route is picked, so the admin page's own host name never reaches a route.
AdminPage.Reserve(app, adminAccess);

// Routing runs inside the log, so a request that fails while its route is picked is logged too.
app.UseRouting();

// Before the token and the key check, so a preflight needs neither and their refusals can be read by the page.
app.UseCors();

app.MapGet("/healthz", (IHostEnvironment env) =>
    Results.Ok(new { status = "Healthy", environment = env.EnvironmentName }));

app.UseAuthentication();
app.UseAuthorization();

// After the token check, so a refused token never reaches the key check and isn't counted.
app.UseMiddleware<ApiKeyMiddleware>();

// Before the bare path redirect, so a turned off route answers 503 at its bare path too.
app.UseMiddleware<DisabledMiddleware>();

app.UseMiddleware<BarePathRedirectMiddleware>();

// After all checks, so tokens, keys, limits and CORS rules work on a mocked route too.
app.UseMiddleware<MockMiddleware>();

// Makes a route's OpenAPI document point at the gateway, still inside the token and key checks.
app.UseMiddleware<OpenApiMiddleware>();

// Only routes with Metadata "CacheSeconds" use it (see CachePolicy).
app.UseOutputCache();

// The last three are what MapReverseProxy() adds by itself. Failover comes before them, so it can run
// them again, and the split before that, so failover stays in the cluster that was picked.
app.MapReverseProxy(proxy =>
{
    proxy.UseMiddleware<SplitMiddleware>();
    proxy.UseMiddleware<FailoverMiddleware>();
    proxy.UseSessionAffinity();
    proxy.UseLoadBalancing();
    proxy.UsePassiveHealthChecks();
});

// The most exact path wins, also between a redirect and a route.
((IEndpointRouteBuilder)app).DataSources.Add(app.Services.GetRequiredService<RedirectEndpoints>());

// Backend health and the route list. No token needed, so backend addresses are shown only in Development.
app.MapGet("/gateway/status", (IProxyStateLookup lookup, IConfiguration config, IHostEnvironment env, TokenAuth tokenAuth, CheckedConfigProvider configProvider, RedirectEndpoints redirects, ApiClients clients) =>
    Results.Text(StatusPage.Render(lookup, config, env, tokenAuth, configProvider.State, redirects.Rules, clients, app.Services.GetRequiredService<Traffic>()), "text/html; charset=utf-8"));

AdminPage.Map(app, adminAccess);

// One page for all APIs. Off outside Development unless Gateway:ShowDocs is true.
ApiDocs.Map(app, app.Configuration, app.Environment);

app.Run();

static async Task WriteErrorPageAsync(HttpContext context, Exception? exception, IHostEnvironment env)
{
    if (context.RequestAborted.IsCancellationRequested)
    {
        return;
    }

    var statusCode = context.Response.StatusCode;
    context.Response.ContentType = "text/html; charset=utf-8";
    context.Response.Headers.CacheControl = "no-store";

    // The reason phrase keeps the HTTP wording, while the page reads like a sentence.
    var reason = ReasonPhrases.GetReasonPhrase(statusCode);
    var title = reason.Length == 0
        ? "Gateway error"
        : reason[..1] + reason[1..].ToLowerInvariant();
    var message = statusCode switch
    {
        StatusCodes.Status413PayloadTooLarge => "The upload is larger than this gateway allows.",
        >= 400 and < 500 => "The gateway could not read this request.",
        StatusCodes.Status500InternalServerError => "The gateway could not handle this request.",
        StatusCodes.Status503ServiceUnavailable => "No backend is available for this address right now.",
        StatusCodes.Status504GatewayTimeout => "The backend took too long to answer.",
        _ => "The backend did not answer.",
    };
    var detail = env.IsDevelopment() && exception is not null
        ? $"{exception.GetType().Name}: {exception.Message}"
        : null;
    var statusLink = statusCode is >= 500 and < 600
        ? """<p><a href="/gateway/status">Backend status</a></p>"""
        : "";
    var detailHtml = string.IsNullOrEmpty(detail)
        ? ""
        : $"<p><code>{WebUtility.HtmlEncode(detail)}</code></p>";
    await context.Response.WriteAsync($$"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{title}}</title>
        <style>
          body { font-family: system-ui, sans-serif; margin: 0; padding: 3rem 1.5rem; background: #f6f7f9; color: #1c2430; }
          main { max-width: 40rem; margin: 0 auto; background: #fff; border: 1px solid #dde1e6; border-radius: 8px; padding: 1.5rem 1.75rem; }
          h1 { font-size: 1.25rem; margin-top: 0; }
          code { font-size: .85rem; color: #5b6472; word-break: break-word; }
          p { line-height: 1.5; }
          a { color: #0b63c5; }
        </style></head>
        <body><main>
          <h1>{{title}}</h1>
          <p>{{message}}</p>
          <p><code>{{WebUtility.HtmlEncode(context.Request.Path)}}</code></p>
          <p>Reference: <code>{{WebUtility.HtmlEncode(context.TraceIdentifier)}}</code></p>
          {{detailHtml}}
          {{statusLink}}
        </main></body></html>
        """);
}

public partial class Program;
