using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.HttpOverrides;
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
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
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

app.MapGet("/healthz", (IHostEnvironment env) =>
    Results.Ok(new { status = "Healthy", environment = env.EnvironmentName }));

app.UseMiddleware<BarePathRedirectMiddleware>();

app.MapReverseProxy();

app.Run();

public partial class Program;
