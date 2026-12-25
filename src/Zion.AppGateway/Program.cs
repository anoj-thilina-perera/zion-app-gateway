using System.Diagnostics;
using System.Net;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Forwarder;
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
    var started = Stopwatch.GetTimestamp();
    await next();

    var error = context.Features.Get<IForwarderErrorFeature>();
    var failed = error is not null && error.Error != ForwarderError.None;
    if (failed && !context.Response.HasStarted)
    {
        await WriteErrorPageAsync(context, error!);
    }

    requestLog.Log(
        failed ? LogLevel.Warning : LogLevel.Information,
        "{Method} {Path}{Query} -> {Status} in {Elapsed} ms{Error}",
        context.Request.Method,
        context.Request.Path,
        context.Request.QueryString,
        context.Response.StatusCode,
        Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds),
        failed ? $" ({error!.Error}: {error.Exception?.Message})" : "");
});

app.MapGet("/healthz", (IHostEnvironment env) =>
    Results.Ok(new { status = "Healthy", environment = env.EnvironmentName }));

app.UseAuthentication();
app.UseAuthorization();

app.UseMiddleware<BarePathRedirectMiddleware>();

app.MapReverseProxy();

// Which backends are up, last error and route list. No token needed: it shows no secrets.
app.MapGet("/gateway/status", (IProxyStateLookup lookup, IConfiguration config, IHostEnvironment env) =>
    Results.Text(StatusPage.Render(lookup, config, env), "text/html; charset=utf-8"));

app.Run();

static async Task WriteErrorPageAsync(HttpContext context, IForwarderErrorFeature error)
{
    var timedOut = error.Error == ForwarderError.RequestTimedOut;
    context.Response.StatusCode = timedOut
        ? StatusCodes.Status504GatewayTimeout
        : StatusCodes.Status502BadGateway;
    context.Response.ContentType = "text/html; charset=utf-8";
    context.Response.Headers.CacheControl = "no-store";

    var title = timedOut ? "Gateway timeout" : "Bad gateway";
    var detail = WebUtility.HtmlEncode(error.Exception?.Message ?? error.Error.ToString());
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
          <p>The backend for <code>{{WebUtility.HtmlEncode(context.Request.Path)}}</code> did not answer.</p>
          <p>This is usually a stopped app, a wrong backend address in the route file, or a request that took too long.</p>
          <p><code>{{detail}}</code></p>
          <p><a href="/gateway/status">Backend status</a></p>
        </main></body></html>
        """);
}

public partial class Program;
