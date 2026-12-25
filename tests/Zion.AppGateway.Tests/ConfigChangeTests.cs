using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zion.AppGateway;

namespace Zion.AppGateway.Tests;

public sealed class ConfigChangeTests(BehaviourBackend backend) : IClassFixture<BehaviourBackend>
{
    [Fact]
    public async Task A_good_change_is_used()
    {
        using var folder = new TempFolder();
        await using var second = new FixedBackend("second");
        await second.InitializeAsync();
        WriteRouteFiles(folder.Dir, RouteFile("dev", "dev-api", backend.Address), RouteFile("qa", "qa-api", backend.Address));
        using var factory = new ConfigGatewayFactory(folder.Dir);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var provider = factory.Services.GetRequiredService<CheckedConfigProvider>();

        Assert.Equal("ok user-id=", await client.GetStringAsync("/dev/shop/api/x"));
        var before = provider.State.InUseSince;
        await Task.Delay(20);

        File.WriteAllText(Path.Combine(folder.Dir, "routes.dev.json"), RouteFile("dev", "dev-api", second.Address));
        Reload(factory);

        await WaitUntilAsync(() => provider.State.InUseSince > before);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "second");
        Assert.Null(provider.State.Refused);
    }

    [Theory]
    [InlineData("half-json")]
    [InlineData("empty")]
    [InlineData("duplicate")]
    [InlineData("deleted")]
    [InlineData("unknown-cluster")]
    [InlineData("no-routes")]
    public async Task A_bad_change_is_refused_and_the_old_configuration_stays_in_use(string kind)
    {
        using var folder = new TempFolder();
        WriteRouteFiles(folder.Dir, RouteFile("dev", "dev-api", backend.Address), RouteFile("qa", "qa-api", backend.Address));
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var factory = new ConfigGatewayFactory(folder.Dir, logs);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var provider = factory.Services.GetRequiredService<CheckedConfigProvider>();

        var devPath = Path.Combine(folder.Dir, "routes.dev.json");
        var expected = kind switch
        {
            "half-json" => "routes.dev.json",
            "empty" => "routes.dev.json",
            "duplicate" => "routes.dev.json",
            "deleted" => "routes.dev.json",
            "unknown-cluster" => "missing-cluster",
            "no-routes" => "environment 'dev'",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        switch (kind)
        {
            case "half-json":
                File.WriteAllText(devPath, "{ \"ReverseProxy\": { \"Routes\": {");
                break;
            case "empty":
                File.WriteAllText(devPath, "");
                break;
            case "duplicate":
                File.WriteAllText(devPath, DuplicateRouteFile(backend.Address));
                break;
            case "deleted":
                File.Delete(devPath);
                break;
            case "unknown-cluster":
                File.WriteAllText(devPath, RouteFile("dev", "dev-api", backend.Address, clusterId: "missing-cluster"));
                break;
            case "no-routes":
                File.WriteAllText(devPath, EmptyRoutesFile());
                break;
        }

        Reload(factory);
        await WaitUntilAsync(() => provider.State.Refused is not null);

        var response = await client.GetAsync("/dev/shop/api/x");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var refused = provider.State.Refused!;
        var problem = Assert.Single(refused.Problems, p => p.Contains(expected, StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Level == LogLevel.Error && l.Message.Contains(problem, StringComparison.Ordinal));

        var status = await client.GetStringAsync("/gateway/status");
        Assert.Contains("change was refused", status);
        Assert.DoesNotContain(problem, status);
    }

    [Fact]
    public async Task After_a_refused_change_a_good_one_is_used_and_the_refusal_is_gone()
    {
        using var folder = new TempFolder();
        WriteRouteFiles(folder.Dir, RouteFile("dev", "dev-api", backend.Address), RouteFile("qa", "qa-api", backend.Address));
        using var factory = new ConfigGatewayFactory(folder.Dir);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var provider = factory.Services.GetRequiredService<CheckedConfigProvider>();

        var devPath = Path.Combine(folder.Dir, "routes.dev.json");
        File.WriteAllText(devPath, "{ \"ReverseProxy\": {");
        Reload(factory);
        await WaitUntilAsync(() => provider.State.Refused is not null);
        Assert.Contains("change was refused", await client.GetStringAsync("/gateway/status"));

        var before = provider.State.InUseSince;
        await Task.Delay(20);
        File.WriteAllText(devPath, RouteFile("dev", "dev-api", backend.Address));
        Reload(factory);

        await WaitUntilAsync(() => provider.State.Refused is null && provider.State.InUseSince > before);
        Assert.DoesNotContain("change was refused", await client.GetStringAsync("/gateway/status"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/dev/shop/api/x")).StatusCode);
    }

    [Fact]
    public async Task File_watcher_refuses_a_broken_file_and_uses_a_change_after_it_is_repaired()
    {
        using var folder = new TempFolder();
        await using var second = new FixedBackend("second");
        await second.InitializeAsync();
        WriteRouteFiles(folder.Dir, RouteFile("dev", "dev-api", backend.Address), RouteFile("qa", "qa-api", backend.Address));
        using var factory = new ConfigGatewayFactory(folder.Dir);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var provider = factory.Services.GetRequiredService<CheckedConfigProvider>();

        var devPath = Path.Combine(folder.Dir, "routes.dev.json");
        var qaPath = Path.Combine(folder.Dir, "routes.qa.json");

        File.WriteAllText(devPath, "{ \"ReverseProxy\": {");
        await WaitUntilAsync(() => provider.State.Refused is not null, 15);
        var firstRefusal = provider.State.Refused!.At;

        File.WriteAllText(qaPath, RouteFile("qa", "qa-api", second.Address));
        await WaitUntilAsync(() => provider.State.Refused is { } refused && refused.At > firstRefusal, 15);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/dev/shop/api/x")).StatusCode);

        File.WriteAllText(devPath, RouteFile("dev", "dev-api", backend.Address));
        await WaitUntilAsync(() => provider.State.Refused is null, 15);
        await WaitForBodyAsync(client, "/qa/shop/api/x", "second", 15);
    }

    [Fact]
    public void Starting_with_a_missing_file_fails_with_all_problems()
    {
        using var folder = new TempFolder();
        File.WriteAllText(Path.Combine(folder.Dir, "routes.qa.json"), RouteFile("qa", "qa-api", backend.Address));
        using var factory = new ConfigGatewayFactory(folder.Dir);

        var exception = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(exception);
        var message = exception!.ToString();
        Assert.Contains("can't start", message);
        Assert.Contains("routes.dev.json is missing.", message);
    }

    [Fact]
    public void Starting_with_routes_that_use_unknown_clusters_fails_with_all_problems()
    {
        using var folder = new TempFolder();
        WriteRouteFiles(
            folder.Dir,
            RouteFile("dev", "dev-api", backend.Address, clusterId: "missing-dev"),
            RouteFile("qa", "qa-api", backend.Address, clusterId: "missing-qa"));
        using var factory = new ConfigGatewayFactory(folder.Dir);

        var exception = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(exception);
        var message = exception!.ToString();
        Assert.Contains("can't start", message);
        Assert.Contains("missing-dev", message);
        Assert.Contains("missing-qa", message);
    }

    [Fact]
    public async Task Development_status_page_lists_the_problem_text()
    {
        using var folder = new TempFolder();
        WriteRouteFiles(folder.Dir, RouteFile("dev", "dev-api", backend.Address), RouteFile("qa", "qa-api", backend.Address));
        using var factory = new ConfigGatewayFactory(folder.Dir, environment: "Development");
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var provider = factory.Services.GetRequiredService<CheckedConfigProvider>();

        File.WriteAllText(Path.Combine(folder.Dir, "routes.dev.json"), "{ \"ReverseProxy\": {");
        Reload(factory);
        await WaitUntilAsync(() => provider.State.Refused is not null);

        var problem = provider.State.Refused!.Problems.Single();
        var status = WebUtility.HtmlDecode(await client.GetStringAsync("/gateway/status"));
        Assert.Contains(problem, status);
    }

    [Fact]
    public async Task The_shipped_configuration_can_be_used_in_production()
    {
        using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.UseEnvironment("Production"));
        var client = factory.CreateClient();

        var response = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static string RouteFile(string environment, string cluster, string address, string? clusterId = null)
    {
        var routeId = $"{environment}-api";
        clusterId ??= cluster;
        return $$"""
            {
              "ReverseProxy": {
                "Routes": {
                  "{{routeId}}": {
                    "ClusterId": "{{clusterId}}",
                    "Match": { "Path": "/shop/api/{**catch-all}" },
                    "Metadata": { "Environment": "{{environment}}" }
                  }
                },
                "Clusters": {
                  "{{cluster}}": { "Destinations": { "d1": { "Address": "{{address}}" } } }
                }
              }
            }
            """;
    }

    private static string DuplicateRouteFile(string address) => $$"""
        {
          "ReverseProxy": {
            "Routes": {
              "dev-api": { "ClusterId": "dev-api", "Match": { "Path": "/shop/api/{**catch-all}" }, "Metadata": { "Environment": "dev" } },
              "dev-api": { "ClusterId": "dev-api", "Match": { "Path": "/shop/api/{**catch-all}" }, "Metadata": { "Environment": "dev" } }
            },
            "Clusters": {
              "dev-api": { "Destinations": { "d1": { "Address": "{{address}}" } } }
            }
          }
        }
        """;

    private static string EmptyRoutesFile() => """
        {
          "ReverseProxy": {
            "Routes": {},
            "Clusters": {}
          }
        }
        """;

    private static void WriteRouteFiles(string folder, string dev, string qa)
    {
        File.WriteAllText(Path.Combine(folder, "routes.dev.json"), dev);
        File.WriteAllText(Path.Combine(folder, "routes.qa.json"), qa);
    }

    private static void Reload(WebApplicationFactory<Program> factory) =>
        ((IConfigurationRoot)factory.Services.GetRequiredService<IConfiguration>()).Reload();

    private static async Task WaitUntilAsync(Func<bool> condition, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("The expected state did not happen in time.");
            }

            await Task.Delay(50);
        }
    }

    private static async Task WaitForBodyAsync(HttpClient client, string path, string expected, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        string? body = null;
        while (DateTime.UtcNow < deadline)
        {
            var response = await client.GetAsync(path);
            body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.OK && body == expected)
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Expected '{expected}' from {path}, got '{body}'.");
    }

    private sealed class ConfigGatewayFactory(
        string folder,
        ConcurrentQueue<(LogLevel Level, string Message)>? logs = null,
        string environment = "Test") : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.UseContentRoot(folder);
            if (logs is not null)
            {
                builder.ConfigureLogging(l => l.AddProvider(new CollectingLoggerProvider(logs)));
            }
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "zion-gateway-" + Guid.NewGuid().ToString("N"));

        public TempFolder() => Directory.CreateDirectory(Dir);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Dir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FixedBackend(string body) : IAsyncLifetime, IAsyncDisposable
    {
        private WebApplication? _app;

        public string Address { get; private set; } = "";

        public async Task InitializeAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            ((IApplicationBuilder)_app).Run(ctx => ctx.Response.WriteAsync(body));
            await _app.StartAsync();
            Address = _app.Urls.First() + "/";
        }

        public async Task DisposeAsync()
        {
            if (_app is not null)
            {
                await _app.DisposeAsync();
            }
        }

        async ValueTask IAsyncDisposable.DisposeAsync() => await DisposeAsync();
    }
}
