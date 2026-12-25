using System.Diagnostics;
using System.Net;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.WebUtilities;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.Model;
using Zion.AppGateway;

var builder = WebApplication.CreateBuilder(args);

// One gateway for dev and QA: each environment's routes are in its own file.
// Environment variables and command-line arguments are added again afterwards,
// so App Service app settings still override values from these files.
builder.Configuration
    .AddJsonFile("routes.dev.json", optional: false, reloadOnChange: true)
    .AddJsonFile("routes.qa.json", optional: false, reloadOnChange: true)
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
builder.Services.Configure<ForwardedHeadersOptions>(trustedProxies.Apply);

var authEnabled = TokenAuth.IsEnabled(builder.Configuration);
if (authEnabled)
{
    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.Authority = builder.Configuration["Gateway:Auth:Authority"];
            options.Audience = builder.Configuration["Gateway:Auth:Audience"];
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new()
            {
                ValidateIssuer = true,
                ValidateAudience = !string.IsNullOrWhiteSpace(options.Audience),
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ValidAudiences = string.IsNullOrWhiteSpace(options.Audience) ? null : [options.Audience],
            };
        });
}
else
{
    // Token checks are not configured, but the scheme still has to exist so that
    // UseAuthentication and a challenge on a protected route behave. With no authority
    // every token fails validation, so a RequireToken route answers 401.
    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer();
}

builder.Services.AddAuthorization(options =>
{
    if (authEnabled)
    {
        // Routes with Metadata "RequireToken": "true" use this policy. Without a valid token
        // the request is rejected here, before it reaches the API.
        options.AddPolicy(TokenAuth.PolicyName, policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(context => context.User.Identity?.IsAuthenticated == true));
    }
    else
    {
        // Auth is not configured but a route still asks for a token: refuse instead of
        // letting the request through unchecked.
        options.AddPolicy(TokenAuth.PolicyName, policy => policy
            .RequireAssertion(_ => false));
    }
});

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
    .AddConfigFilter<GatewayConfigFilter>()
    .AddTransforms<PrefixTransformProvider>();

// The default needs 10 requests a minute, which dev and QA rarely get.
builder.Services.Configure<TransportFailureRateHealthPolicyOptions>(o => o.MinimalTotalCountThreshold = 1);

// Application Insights, only when the connection string is set (App Service app setting).
if (!string.IsNullOrWhiteSpace(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
{
    builder.Services.AddOpenTelemetry().UseAzureMonitor();
}

var app = builder.Build();

app.UseForwardedHeaders();

// One line per request: method, path, status and duration, plus the proxy error when there was one.
var requestLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Gateway.Requests");
app.Use(async (context, next) =>
{
    // The query string can carry tokens and personal data, so it is kept out of the log
    // line and out of the trace, which Azure Monitor would otherwise send in full.
    context.Features.Get<IHttpActivityFeature>()?.Activity.SetTag("url.query", null);

    var started = Stopwatch.GetTimestamp();
    await next();

    var error = context.Features.Get<IForwarderErrorFeature>();
    var failed = error is not null && error.Error != ForwarderError.None;
    if (failed && !context.Response.HasStarted)
    {
        await WriteErrorPageAsync(context, error!, app.Environment);
    }

    requestLog.Log(
        failed ? LogLevel.Warning : LogLevel.Information,
        "{Method} {Path} -> {Status} in {Elapsed} ms{Error}",
        context.Request.Method,
        context.Request.Path,
        context.Response.StatusCode,
        Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds),
        failed ? $" ({context.TraceIdentifier} {error!.Error}: {error.Exception?.Message})" : "");
});

app.MapGet("/healthz", (IHostEnvironment env) =>
    Results.Ok(new { status = "Healthy", environment = env.EnvironmentName }));

app.UseAuthentication();
app.UseAuthorization();

app.UseMiddleware<BarePathRedirectMiddleware>();

app.MapReverseProxy();

// Backend health and the route list. No token needed, so backend addresses are shown only in Development.
app.MapGet("/gateway/status", (IProxyStateLookup lookup, IConfiguration config, IHostEnvironment env) =>
    Results.Text(StatusPage.Render(lookup, config, env), "text/html; charset=utf-8"));

app.Run();

static async Task WriteErrorPageAsync(HttpContext context, IForwarderErrorFeature error, IHostEnvironment env)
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
        StatusCodes.Status503ServiceUnavailable => "No backend is available for this address right now.",
        StatusCodes.Status504GatewayTimeout => "The backend took too long to answer.",
        _ => "The backend did not answer.",
    };
    var detail = env.IsDevelopment()
        ? error.Exception?.Message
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
