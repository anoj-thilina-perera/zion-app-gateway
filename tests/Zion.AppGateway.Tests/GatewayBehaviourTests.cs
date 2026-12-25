using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Model;
using Zion.AppGateway;

namespace Zion.AppGateway.Tests;

/// <summary>A backend that redirects, sets cookies or fails on demand.</summary>
public sealed class BehaviourBackend : IAsyncLifetime
{
    private WebApplication? _app;

    public string Address { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        ((IApplicationBuilder)_app).Run(async ctx =>
        {
            switch (ctx.Request.Path.Value)
            {
                case "/redirect":
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers.Location = "/login?next=%2Fhome";
                    break;
                case "/redirect-absolute":
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers.Location = $"{ctx.Request.Scheme}://{ctx.Request.Host}/signed-in";
                    break;
                case "/redirect-other-host":
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers.Location = "https://accounts.example.com/login";
                    break;
                case "/redirect-to":
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers.Location = ctx.Request.Query["loc"].ToString();
                    break;
                case "/cookie":
                    ctx.Response.Headers.Append("Set-Cookie", "session=abc; Path=/; HttpOnly; SameSite=Lax");
                    ctx.Response.Headers.Append("Set-Cookie", "app=xyz; Path=/app; Secure");
                    break;
                case "/boom":
                    ctx.Abort();
                    break;
                default:
                    await ctx.Response.WriteAsync($"ok user-id={ctx.Request.Headers["X-User-Id"]}");
                    break;
            }
        });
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

public sealed class BehaviourGatewayFactory(string backend, Dictionary<string, string?>? extra = null)
    : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Test");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["ReverseProxy:Routes:ui:ClusterId"] = "backend",
                ["ReverseProxy:Routes:ui:Match:Path"] = "/shop/app/{**catch-all}",
                ["ReverseProxy:Routes:ui:Metadata:RedirectBarePath"] = "true",
                ["ReverseProxy:Routes:api:ClusterId"] = "backend",
                ["ReverseProxy:Routes:api:Match:Path"] = "/shop/api/{**catch-all}",
                ["ReverseProxy:Clusters:backend:Destinations:d1:Address"] = backend,
            };
            if (extra is not null)
            {
                foreach (var pair in extra)
                {
                    settings[pair.Key] = pair.Value;
                }
            }

            cfg.AddInMemoryCollection(settings);
        });
    }
}

public sealed class ResponseRewriteTests(BehaviourBackend backend) : IClassFixture<BehaviourBackend>
{
    private HttpClient Client(Dictionary<string, string?>? extra = null) =>
        new BehaviourGatewayFactory(backend.Address, extra)
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task Relative_redirect_is_moved_under_the_prefix()
    {
        var response = await Client().GetAsync("/shop/api/redirect");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/shop/api/login?next=%2Fhome", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Redirect_to_the_backends_own_host_becomes_a_relative_path()
    {
        var response = await Client().GetAsync("/shop/api/redirect-absolute");

        Assert.Equal("/shop/api/signed-in", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Redirect_to_another_host_is_left_alone()
    {
        var response = await Client().GetAsync("/shop/api/redirect-other-host");

        Assert.Equal("https://accounts.example.com/login", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Cookie_paths_are_moved_under_the_prefix()
    {
        var response = await Client().GetAsync("/shop/api/cookie");
        var cookies = response.Headers.GetValues("Set-Cookie").ToArray();

        Assert.Equal(2, cookies.Length);
        Assert.Contains("session=abc", cookies[0]);
        Assert.Equal("Path=/shop", ExtractPath(cookies[0]));
        Assert.Contains("HttpOnly", cookies[0]);
        Assert.Contains("SameSite=Lax", cookies[0]);
        Assert.Equal("Path=/shop/api/app", ExtractPath(cookies[1]));
        Assert.Contains("Secure", cookies[1]);
    }

    [Fact]
    public async Task Client_cannot_set_the_user_id_header()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/shop/api/whoami");
        request.Headers.Add("X-User-Id", "someone-else");

        var body = await (await Client().SendAsync(request)).Content.ReadAsStringAsync();

        Assert.Equal("ok user-id=", body);
    }

    [Fact]
    public async Task Dev_and_qa_cookies_do_not_share_a_path()
    {
        // Same backend, two prefixes: the cookie paths must differ or QA overwrites dev's token.
        var client = Client(new()
        {
            ["ReverseProxy:Routes:storeDev:ClusterId"] = "backend",
            ["ReverseProxy:Routes:storeDev:Match:Path"] = "/store/api/{**catch-all}",
            ["ReverseProxy:Routes:storeDev:Metadata:Environment"] = "dev",
            ["ReverseProxy:Routes:storeQa:ClusterId"] = "backend",
            ["ReverseProxy:Routes:storeQa:Match:Path"] = "/store/api/{**catch-all}",
            ["ReverseProxy:Routes:storeQa:Metadata:Environment"] = "qa",
        });

        var devCookie = (await client.GetAsync("/dev/store/api/cookie")).Headers.GetValues("Set-Cookie").First();
        var qaCookie = (await client.GetAsync("/qa/store/api/cookie")).Headers.GetValues("Set-Cookie").First();

        Assert.Equal("Path=/dev/store", ExtractPath(devCookie));
        Assert.Equal("Path=/qa/store", ExtractPath(qaCookie));
    }

    [Fact]
    public async Task Redirect_to_a_second_destinations_own_host_stays_on_the_gateway()
    {
        var second = new BehaviourBackend();
        await second.InitializeAsync();
        try
        {
            var client = Client(new()
            {
                ["ReverseProxy:Clusters:backend:LoadBalancingPolicy"] = "RoundRobin",
                ["ReverseProxy:Clusters:backend:Destinations:d0:Address"] = second.Address,
            });

            // Round robin reaches both destinations, so both addresses have to be known.
            for (var i = 0; i < 4; i++)
            {
                var response = await client.GetAsync("/shop/api/redirect-absolute");

                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                Assert.Equal("/shop/api/signed-in", response.Headers.Location!.OriginalString);
            }
        }
        finally
        {
            await second.DisposeAsync();
        }
    }

    [Fact]
    public async Task Redirect_to_the_gateways_own_host_gets_the_prefix()
    {
        var loc = Uri.EscapeDataString("http://localhost/login");
        var response = await Client().GetAsync($"/shop/api/redirect-to?loc={loc}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/shop/api/login", response.Headers.Location!.OriginalString);
    }

    private static string ExtractPath(string cookie) =>
        Regex.Match(cookie, "Path=[^;]+").Value;
}

public sealed class FailurePageTests(BehaviourBackend backend) : IClassFixture<BehaviourBackend>
{
    [Fact]
    public async Task Backend_failure_shows_a_readable_page_and_502()
    {
        var client = new BehaviourGatewayFactory(backend.Address)
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // The route points at a live backend, but an abort mid-request gives a proxy error.
        var response = await client.GetAsync("/shop/api/boom");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Bad gateway", body);
        Assert.Contains("/shop/api/boom", body);
    }

    [Fact]
    public async Task Status_page_lists_clusters_and_routes()
    {
        var client = new BehaviourGatewayFactory(backend.Address)
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/gateway/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Backends", body);
        Assert.Contains("backend", body);
        Assert.Contains("/shop/api/{**catch-all}", body);
        Assert.Contains("Auth: off", body);
    }

    [Fact]
    public async Task Healthz_still_reports_healthy_when_a_backend_is_down()
    {
        // App Service polls /healthz, so it must stay a plain OK of the gateway's own state.
        var client = new BehaviourGatewayFactory(backend.Address)
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/healthz");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Healthy", body);
    }
}

public sealed class TokenPolicyTests
{
    [Fact]
    public void RequireToken_route_gets_the_policy_and_fails_without_a_token()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Test");
            b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReverseProxy:Routes:api:ClusterId"] = "backend",
                ["ReverseProxy:Routes:api:Match:Path"] = "/shop/api/{**catch-all}",
                ["ReverseProxy:Routes:api:Metadata:RequireToken"] = "true",
                ["ReverseProxy:Clusters:backend:Destinations:d1:Address"] = "http://127.0.0.1:1/",
            }));
        });

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        factory.CreateClient(); // start the host so the routes are loaded

        var routes = factory.Services.GetRequiredService<IProxyStateLookup>().GetRoutes();
        Assert.Contains(routes, r => r.Config.AuthorizationPolicy == TokenAuth.PolicyName);

        // With auth not configured the policy refuses everyone rather than letting the request through.
        var response = client.GetAsync("/shop/api/x").GetAwaiter().GetResult();
        Assert.NotEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.False(response.IsSuccessStatusCode);
        Assert.True(
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"expected 401/403, got {(int)response.StatusCode}");
    }
}

public sealed class TrustedProxyTests
{
    [Fact]
    public void Default_outside_app_service_does_not_trust_forwarded_headers()
    {
        var config = new ConfigurationBuilder().Build();
        var policy = TrustedProxyPolicy.From(config, new TestEnvironment("Production"));

        Assert.False(policy.Enabled);
    }

    [Fact]
    public void Configured_range_is_trusted()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Gateway:TrustedProxies:0"] = "10.0.0.0/8",
                ["Gateway:TrustedProxies:1"] = "203.0.113.7",
            })
            .Build();
        var policy = TrustedProxyPolicy.From(config, new TestEnvironment("Production"));

        Assert.True(policy.Enabled);
        Assert.False(policy.TrustAny);
        Assert.Equal("10.0.0.0/8", policy.Networks.Single().ToString());
        Assert.Equal("203.0.113.7", policy.Proxies.Single().ToString());
    }

    [Fact]
    public void Star_trusts_any_sender()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Gateway:TrustedProxies:0"] = "*" })
            .Build();

        var policy = TrustedProxyPolicy.From(config, new TestEnvironment("Production"));

        Assert.True(policy.TrustAny);
    }

    [Fact]
    public void Development_trusts_forwarded_headers_for_local_runs()
    {
        var config = new ConfigurationBuilder().Build();

        Assert.True(TrustedProxyPolicy.From(config, new TestEnvironment("Development")).TrustAny);
    }

    // 203.0.113.9 is the user, 198.51.100.1 Cloudflare, 169.254.0.1 the front end of App Service.
    [Theory]
    [InlineData("203.0.113.9, 198.51.100.1:4711", "203.0.113.9")]
    [InlineData("1.1.1.1, 203.0.113.9, 198.51.100.1", "203.0.113.9")]
    [InlineData("1.1.1.1, 203.0.113.9", "203.0.113.9")]
    [InlineData("203.0.113.9", "203.0.113.9")]
    public async Task On_app_service_a_list_adds_the_proxies_in_front_of_it(string forwardedFor, string expected)
    {
        var result = await ReadAsync(OnAppService("198.51.100.0/24"), "169.254.0.1", forwardedFor);

        Assert.Equal((expected, "https"), result);
    }

    [Theory]
    [InlineData()]
    [InlineData("*")]
    public async Task On_app_service_without_a_list_only_the_last_address_is_believed(params string[] entries)
    {
        var result = await ReadAsync(OnAppService(entries), "169.254.0.1", "1.1.1.1, 203.0.113.9");

        Assert.Equal(("203.0.113.9", "https"), result);
    }

    [Theory]
    [InlineData("10.0.0.5", "203.0.113.9, 198.51.100.1, 10.0.0.6", "203.0.113.9", "https")]
    [InlineData("10.0.0.5", "1.1.1.1, 203.0.113.9, 10.0.0.6", "203.0.113.9", "https")]
    [InlineData("203.0.113.9", "1.1.1.1", "203.0.113.9", "http")]
    public async Task Elsewhere_every_proxy_on_the_list_is_believed_and_nobody_else(
        string sender, string forwardedFor, string expected, string scheme)
    {
        var settings = Settings("10.0.0.0/8", "198.51.100.1");

        Assert.Equal((expected, scheme), await ReadAsync(settings, sender, forwardedFor));
    }

    [Fact]
    public void The_switch_of_asp_net_core_does_not_read_the_headers_once_more()
    {
        using var factory = new BehaviourGatewayFactory("http://127.0.0.1:1/")
            .WithWebHostBuilder(builder => builder.UseSetting("ForwardedHeaders_Enabled", "true"));

        var options = factory.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

        Assert.Equal(ForwardedHeaders.None, options.ForwardedHeaders);
    }

    [Fact]
    public async Task Elsewhere_without_a_list_nobody_is_believed()
    {
        Assert.Equal(("10.0.0.5", "http"), await ReadAsync(Settings(), "10.0.0.5", "203.0.113.9"));
    }

    private static Dictionary<string, string?> Settings(params string[] entries) =>
        entries.Select((entry, index) => (entry, index))
            .ToDictionary(item => $"Gateway:TrustedProxies:{item.index}", item => (string?)item.entry);

    private static Dictionary<string, string?> OnAppService(params string[] entries) =>
        new(Settings(entries)) { ["WEBSITE_HOSTNAME"] = "gateway.azurewebsites.net" };

    /// <summary>The client address and scheme that the rest of the gateway sees.</summary>
    private static async Task<(string? Address, string Scheme)> ReadAsync(
        Dictionary<string, string?> settings, string sender, string forwardedFor)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        TrustedProxyPolicy.From(configuration, new TestEnvironment("Production")).UseIn(app);
        app.Run(_ => Task.CompletedTask);

        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Parse(sender);
        context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        await app.Build()(context);
        return (context.Connection.RemoteIpAddress?.ToString(), context.Request.Scheme);
    }

    [Fact]
    public void Bad_entry_is_rejected_loudly()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Gateway:TrustedProxies:0"] = "not-an-ip" })
            .Build();

        Assert.Throws<InvalidOperationException>(
            () => TrustedProxyPolicy.From(config, new TestEnvironment("Production")));
    }

    private sealed class TestEnvironment(string name) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Zion.AppGateway";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
