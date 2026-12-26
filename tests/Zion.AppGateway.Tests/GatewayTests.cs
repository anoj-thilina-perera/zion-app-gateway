using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway.Tests;

/// <summary>A real HTTP backend that returns what it received.</summary>
public sealed class EchoBackend : IAsyncLifetime
{
    private WebApplication? _app;

    public string Address { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        ((IApplicationBuilder)_app).Run(ctx => ctx.Response.WriteAsJsonAsync(new Echo(
            ctx.Request.Path.Value ?? "",
            ctx.Request.QueryString.Value ?? "",
            ctx.Request.Host.Value ?? "",
            ctx.Request.Headers["X-Forwarded-Prefix"].ToString(),
            ctx.Request.Headers["X-Forwarded-Host"].ToString(),
            ctx.Request.Headers["X-Forwarded-Proto"].ToString(),
            ctx.Request.Headers["X-Forwarded-For"].ToString())));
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
}

public sealed record Echo(
    string Path, string Query, string Host,
    string ForwardedPrefix, string ForwardedHost, string ForwardedProto, string ForwardedFor);

public sealed class TestGatewayFactory(string backend) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:ui:ClusterId"] = "backend",
            ["ReverseProxy:Routes:ui:Match:Path"] = "/shop/app/{**catch-all}",
            ["ReverseProxy:Routes:ui:Metadata:RedirectBarePath"] = "true",
            ["ReverseProxy:Routes:api:ClusterId"] = "backend",
            ["ReverseProxy:Routes:api:Match:Path"] = "/shop/api/{**catch-all}",
            ["ReverseProxy:Routes:auth:ClusterId"] = "backend",
            ["ReverseProxy:Routes:auth:Match:Path"] = "/auth/{**catch-all}",
            ["ReverseProxy:Routes:auth:Metadata:KeepPrefix"] = "true",
            ["ReverseProxy:Clusters:backend:Destinations:d1:Address"] = backend,
        }));
    }
}

public sealed class GatewayTests(EchoBackend backend) : IClassFixture<EchoBackend>, IDisposable
{
    private readonly TestGatewayFactory _factory = new(backend.Address);

    private HttpClient Client() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Strips_prefix_and_keeps_query()
    {
        var echo = await Client().GetFromJsonAsync<Echo>("/shop/api/orders/5?x=1&y=2");

        Assert.Equal("/orders/5", echo!.Path);
        Assert.Equal("?x=1&y=2", echo.Query);
    }

    [Fact]
    public async Task Prefix_match_ignores_case()
    {
        var echo = await Client().GetFromJsonAsync<Echo>("/SHOP/API/orders");

        Assert.Equal("/orders", echo!.Path);
    }

    [Fact]
    public async Task Sends_prefix_and_gateway_host_to_backend()
    {
        var echo = await Client().GetFromJsonAsync<Echo>("/shop/api/x");

        Assert.Equal("/shop/api", echo!.ForwardedPrefix);
        Assert.Equal("localhost", echo.ForwardedHost);
        // Host header is the backend's own host, as App Service requires.
        Assert.Equal(new Uri(backend.Address).Authority, echo.Host);
    }

    [Fact]
    public async Task Passes_on_https_and_client_ip_from_app_service_front_end()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/shop/api/x");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-For", "203.0.113.5");

        var response = await Client().SendAsync(request);
        var echo = await response.Content.ReadFromJsonAsync<Echo>();

        Assert.Equal("https", echo!.ForwardedProto);
        Assert.Equal("203.0.113.5", echo.ForwardedFor);
    }

    [Fact]
    public async Task Client_cannot_spoof_the_prefix_header()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/auth/realms/demo");
        request.Headers.Add("X-Forwarded-Prefix", "/evil");

        var echo = await (await Client().SendAsync(request)).Content.ReadFromJsonAsync<Echo>();

        Assert.Equal("", echo!.ForwardedPrefix);
    }

    [Fact]
    public async Task KeepPrefix_route_forwards_full_path()
    {
        var echo = await Client().GetFromJsonAsync<Echo>("/auth/realms/demo/protocol");

        Assert.Equal("/auth/realms/demo/protocol", echo!.Path);
    }

    [Theory]
    [InlineData("/shop/app", "/shop/app/")]
    [InlineData("/shop/app?lang=en", "/shop/app/?lang=en")]
    [InlineData("/Shop/App", "/shop/app/")]
    public async Task Ui_bare_path_redirects_to_trailing_slash(string requested, string location)
    {
        var response = await Client().GetAsync(requested);

        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal(location, response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Ui_with_trailing_slash_is_proxied_to_root()
    {
        var echo = await Client().GetFromJsonAsync<Echo>("/shop/app/");

        Assert.Equal("/", echo!.Path);
    }

    [Fact]
    public async Task Api_bare_path_is_not_redirected()
    {
        var response = await Client().GetAsync("/shop/api");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_path_returns_404()
    {
        var response = await Client().GetAsync("/not-a-route/x");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Health_endpoint_answers()
    {
        var response = await Client().GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

/// <summary>
/// Loads the real services.json and route files, so a broken file fails the build. These tests hold for
/// any valid files, so a new service needs no change here.
/// </summary>
public sealed class EnvironmentRouteTests
{
    private static WebApplicationFactory<Program> Gateway(Dictionary<string, string?>? settings = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Test");
            if (settings is not null)
            {
                b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(settings));
            }
        });

    private static List<RouteModel> EnvironmentRoutes(WebApplicationFactory<Program> factory, string environment)
    {
        factory.CreateClient(); // starts the host, which loads and filters the routes
        return factory.Services.GetRequiredService<IProxyStateLookup>().GetRoutes()
            .Where(r => r.Config.Metadata?.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey) == environment)
            .ToList();
    }

    // A mock of one call has an exact path, so it has no prefix.
    private static string[] Prefixes(IEnumerable<RouteModel> routes) =>
        routes.Select(r => RouteConventions.GetPrefix(r.Config)).OfType<string>().Order().ToArray();

    [Theory]
    [InlineData("dev")]
    [InlineData("qa")]
    public void Path_mode_puts_the_environment_in_front_of_production_paths(string environment)
    {
        using var factory = Gateway();
        var routes = EnvironmentRoutes(factory, environment);

        foreach (var route in routes)
        {
            Assert.StartsWith($"/{environment}/", route.Config.Match.Path!);
            Assert.True(route.Config.Match.Hosts is null or { Count: 0 });
        }
    }

    [Fact]
    public void A_cluster_gets_the_general_timeout_unless_it_has_its_own()
    {
        using var factory = Gateway(new()
        {
            ["Gateway:BackendTimeout"] = "00:03:00",
            ["ReverseProxy:Clusters:plain:Destinations:d1:Address"] = "https://plain.example.com/",
            ["ReverseProxy:Clusters:slow:Destinations:d1:Address"] = "https://slow.example.com/",
            ["ReverseProxy:Clusters:slow:HttpRequest:ActivityTimeout"] = "00:20:00",
        });
        var clusters = factory.Services.GetRequiredService<IProxyStateLookup>();

        Assert.Equal(TimeSpan.FromMinutes(3), Timeout("plain"));
        Assert.Equal(TimeSpan.FromMinutes(20), Timeout("slow"));

        TimeSpan? Timeout(string id) =>
            clusters.TryGetCluster(id, out var cluster) ? cluster.Model.Config.HttpRequest?.ActivityTimeout : null;
    }

    [Fact]
    public void Host_mode_keeps_production_paths_and_matches_the_host()
    {
        using var pathMode = Gateway();
        using var hostMode = Gateway(new()
        {
            ["Gateway:Hosts:dev"] = "dev-gw.example.test",
            ["Gateway:Hosts:qa"] = "qa-gw.example.test",
        });

        foreach (var environment in new[] { "dev", "qa" })
        {
            var pathRoutes = EnvironmentRoutes(pathMode, environment);
            var hostRoutes = EnvironmentRoutes(hostMode, environment);

            Assert.All(hostRoutes, route => Assert.Equal(new[] { $"{environment}-gw.example.test" }, route.Config.Match.Hosts));
            Assert.Equal(
                Prefixes(pathRoutes).Select(prefix => prefix[$"/{environment}".Length..]).Order().ToArray(),
                Prefixes(hostRoutes));
        }
    }

    [Fact]
    public async Task Real_routes_redirect_bare_ui_paths()
    {
        using var factory = Gateway();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var routes = factory.Services.GetRequiredService<IProxyStateLookup>().GetRoutes()
            .Where(route => RouteConventions.IsSet(route.Config, RouteConventions.RedirectBarePath))
            // These ask for the key or token first.
            .Where(route => !RouteConventions.IsSet(route.Config, GatewayConfigFilter.RequireApiKey)
                && !RouteConventions.IsSet(route.Config, GatewayConfigFilter.RequireTokenKey))
            .ToList();

        foreach (var route in routes)
        {
            var prefix = RouteConventions.GetPrefix(route.Config);
            Assert.NotNull(prefix);
            var response = await client.GetAsync($"{prefix}?x=1");

            Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
            Assert.Equal($"{prefix}/?x=1", response.Headers.Location!.OriginalString);
        }
    }

    [Fact]
    public async Task Path_mode_needs_the_environment_segment()
    {
        using var factory = Gateway(new()
        {
            ["ReverseProxy:Routes:dev-answer:Match:Path"] = "/answer-of-this-test",
            ["ReverseProxy:Routes:dev-answer:Metadata:Environment"] = "dev",
            ["ReverseProxy:Routes:dev-answer:Metadata:Mock"] = "answer-of-this-test",
            ["Mocks:answer-of-this-test:Body"] = "hello",
        });
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/dev/answer-of-this-test")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/answer-of-this-test")).StatusCode);
    }
}
