using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Zion.AppGateway.Tests;

/// <summary>A backend that counts requests, reports the method, and sets its own CORS headers at /own-cors.</summary>
public sealed class CorsBackend : IAsyncLifetime
{
    private WebApplication? _app;
    private int _count;

    public string Address { get; private set; } = "";

    public int Count => Volatile.Read(ref _count);

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        ((IApplicationBuilder)_app).Run(async context =>
        {
            Interlocked.Increment(ref _count);
            if (context.Request.Path.Value?.EndsWith("/own-cors", StringComparison.Ordinal) == true)
            {
                context.Response.Headers.Append("Access-Control-Allow-Origin", "*");
                context.Response.Headers.Append("Access-Control-Allow-Credentials", "true");
            }

            await context.Response.WriteAsync($"method={context.Request.Method}");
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

/// <summary>Tests CORS rules on routes end to end.</summary>
public sealed class CorsTests(CorsBackend backend) : IClassFixture<CorsBackend>
{
    private const string Allowed = "https://app.example.com";
    private const string Other = "https://other.example.com";

    [Fact]
    public async Task Preflight_is_answered_by_the_gateway_with_all_headers_and_methods_allowed()
    {
        var settings = new Dictionary<string, string?>();
        AddRule(settings, "dev", [Allowed]);
        AddRoute(settings, "api", "/api/{**catch-all}", "dev");
        AddRoute(settings, "both", "/both/api/{**catch-all}", "dev", requireToken: true, requireApiKey: true);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using var response = await client.SendAsync(Preflight("/api/x", Allowed, "PUT", "authorization,x-api-key"));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal([Allowed], HeaderValues(response, "Access-Control-Allow-Origin"));
        Assert.True(HeaderListAllows(Header(response, "Access-Control-Allow-Methods"), "PUT"));
        Assert.True(HeaderListAllows(Header(response, "Access-Control-Allow-Headers"), "authorization"));
        Assert.True(HeaderListAllows(Header(response, "Access-Control-Allow-Headers"), "x-api-key"));
        Assert.Equal("600", Header(response, "Access-Control-Max-Age"));
        Assert.Equal(before, backend.Count);

        using var protectedResponse = await client.SendAsync(Preflight("/both/api/x", Allowed, "PUT", "authorization,x-api-key"));

        Assert.Equal(HttpStatusCode.NoContent, protectedResponse.StatusCode);
        Assert.Equal([Allowed], HeaderValues(protectedResponse, "Access-Control-Allow-Origin"));
        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Preflight_from_an_unknown_page_is_refused_by_the_gateway()
    {
        var settings = new Dictionary<string, string?>();
        AddRule(settings, "dev", [Allowed]);
        AddRoute(settings, "api", "/api/{**catch-all}", "dev");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using var response = await client.SendAsync(Preflight("/api/x", Other));

        Assert.Empty(HeaderValues(response, "Access-Control-Allow-Origin"));
        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Actual_response_has_cors_headers_and_exposes_the_standard_ones()
    {
        var settings = new Dictionary<string, string?>();
        AddRule(settings, "dev", [Allowed], exposedHeaders: ["X-Total-Count"]);
        AddRoute(settings, "api", "/api/{**catch-all}", "dev");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var allowed = await client.SendAsync(Get("/api/x", Allowed));

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("method=GET", await allowed.Content.ReadAsStringAsync());
        Assert.Equal([Allowed], HeaderValues(allowed, "Access-Control-Allow-Origin"));
        var exposed = Header(allowed, "Access-Control-Expose-Headers");
        Assert.True(HeaderListContains(exposed, "Retry-After"));
        Assert.True(HeaderListContains(exposed, "WWW-Authenticate"));
        Assert.True(HeaderListContains(exposed, "X-Total-Count"));

        using var other = await client.SendAsync(Get("/api/x", Other));

        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Empty(HeaderValues(other, "Access-Control-Allow-Origin"));

        using var withoutOrigin = await client.SendAsync(Get("/api/x"));

        Assert.Equal(HttpStatusCode.OK, withoutOrigin.StatusCode);
        Assert.Empty(HeaderValues(withoutOrigin, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Gateway_refusals_still_carry_the_cors_headers()
    {
        var blockedKey = ApiKey.Create();
        var limitKey = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRule(settings, "dev", [Allowed]);
        AddRoute(settings, "token", "/token/api/{**catch-all}", "dev", requireToken: true);
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", "dev", requireApiKey: true);
        AddRoute(settings, "dead", "/dead/api/{**catch-all}", "dev", cluster: "dead");
        AddRoute(settings, "other", "/other/api/{**catch-all}", requireApiKey: true);
        settings["ReverseProxy:Clusters:dead:Destinations:d1:Address"] = "http://127.0.0.1:1/";
        AddClient(settings, "blocked", blockedKey, route: "other");
        AddClient(settings, "limited", limitKey, requestsPerDay: "1");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var tokenMissing = await client.SendAsync(Get("/token/api/x", Allowed));
        Assert.Equal(HttpStatusCode.Unauthorized, tokenMissing.StatusCode);
        Assert.Equal([Allowed], HeaderValues(tokenMissing, "Access-Control-Allow-Origin"));

        using var keyMissing = await client.SendAsync(Get("/keyed/api/x", Allowed));
        Assert.Equal(HttpStatusCode.Unauthorized, keyMissing.StatusCode);
        Assert.Equal([Allowed], HeaderValues(keyMissing, "Access-Control-Allow-Origin"));

        using var blockedRequest = Get("/keyed/api/x", Allowed);
        blockedRequest.Headers.TryAddWithoutValidation("X-Api-Key", blockedKey);
        using var blocked = await client.SendAsync(blockedRequest);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal([Allowed], HeaderValues(blocked, "Access-Control-Allow-Origin"));

        using var firstLimitRequest = Get("/keyed/api/x", Allowed);
        firstLimitRequest.Headers.TryAddWithoutValidation("X-Api-Key", limitKey);
        using var first = await client.SendAsync(firstLimitRequest);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var limitedRequest = Get("/keyed/api/x", Allowed);
        limitedRequest.Headers.TryAddWithoutValidation("X-Api-Key", limitKey);
        using var limited = await client.SendAsync(limitedRequest);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal([Allowed], HeaderValues(limited, "Access-Control-Allow-Origin"));
        Assert.NotNull(limited.Headers.RetryAfter);

        using var dead = await client.SendAsync(Get("/dead/api/x", Allowed));
        Assert.Equal(HttpStatusCode.BadGateway, dead.StatusCode);
        Assert.Equal([Allowed], HeaderValues(dead, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Credentials_header_follows_the_rule()
    {
        var settings = new Dictionary<string, string?>();
        AddRule(settings, "with-creds", [Allowed], credentials: true);
        AddRule(settings, "without-creds", [Allowed]);
        AddRoute(settings, "with", "/with/api/{**catch-all}", "with-creds");
        AddRoute(settings, "without", "/without/api/{**catch-all}", "without-creds");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var with = await client.SendAsync(Get("/with/api/x", Allowed));
        Assert.Equal(["true"], HeaderValues(with, "Access-Control-Allow-Credentials"));

        using var without = await client.SendAsync(Get("/without/api/x", Allowed));
        Assert.Empty(HeaderValues(without, "Access-Control-Allow-Credentials"));
    }

    [Theory]
    [InlineData("https://a.example.com", "sub", "https://a.example.com")]
    [InlineData("https://a.b.example.com", "sub", "https://a.b.example.com")]
    [InlineData("https://example.com", "sub", null)]
    [InlineData("http://a.example.com", "sub", null)]
    [InlineData("https://a.example.com:8443", "sub", null)]
    [InlineData("https://aexample.com", "sub", null)]
    [InlineData("https://a.example.com.evil.com", "sub", null)]
    [InlineData("https://anything.example.org", "any", "*")]
    [InlineData("null", "any", "*")]
    [InlineData("http://localhost:5173", "local", "http://localhost:5173")]
    [InlineData("http://localhost:5174", "local", null)]
    [InlineData("https://localhost:5173", "local", null)]
    [InlineData("null", "local", null)]
    public async Task Origins_allow_only_the_configured_pages(string origin, string rule, string? expected)
    {
        var settings = new Dictionary<string, string?>();
        AddRule(settings, "sub", ["https://*.example.com"]);
        AddRule(settings, "any", ["*"]);
        AddRule(settings, "local", ["http://localhost:5173"]);
        AddRoute(settings, "sub", "/sub/api/{**catch-all}", "sub");
        AddRoute(settings, "any", "/any/api/{**catch-all}", "any");
        AddRoute(settings, "local", "/local/api/{**catch-all}", "local");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var response = await client.SendAsync(Get($"/{rule}/api/x", origin));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        if (expected is null)
        {
            Assert.Empty(HeaderValues(response, "Access-Control-Allow-Origin"));
        }
        else
        {
            Assert.Equal([expected], HeaderValues(response, "Access-Control-Allow-Origin"));
        }
    }

    [Fact]
    public async Task Backend_cors_headers_are_replaced_and_untouched_without_a_rule()
    {
        var settings = new Dictionary<string, string?>();
        AddRule(settings, "dev", [Allowed]);
        AddRoute(settings, "own", "/own/{**catch-all}", "dev");
        AddRoute(settings, "kept", "/kept/{**catch-all}", "dev", keepPrefix: true);
        AddRoute(settings, "plain", "/plain/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        foreach (var path in new[] { "/own/own-cors", "/kept/own-cors" })
        {
            using var allowed = await client.SendAsync(Get(path, Allowed));
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            Assert.Equal([Allowed], HeaderValues(allowed, "Access-Control-Allow-Origin"));
            Assert.Empty(HeaderValues(allowed, "Access-Control-Allow-Credentials"));

            using var other = await client.SendAsync(Get(path, Other));
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);
            Assert.DoesNotContain(
                other.Headers,
                header => header.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
        }

        using var plain = await client.SendAsync(Get("/plain/own-cors", Allowed));
        Assert.Equal(["*"], HeaderValues(plain, "Access-Control-Allow-Origin"));
        Assert.Equal(["true"], HeaderValues(plain, "Access-Control-Allow-Credentials"));

        var before = backend.Count;
        using var plainPreflight = await client.SendAsync(Preflight("/plain/own-cors", Allowed, "GET"));
        Assert.Equal(HttpStatusCode.OK, plainPreflight.StatusCode);
        Assert.Equal("method=OPTIONS", await plainPreflight.Content.ReadAsStringAsync());
        Assert.Equal(before + 1, backend.Count);
    }

    [Fact]
    public async Task Rule_changes_apply_without_a_restart_and_refused_changes_keep_the_old_rules()
    {
        const string originA = "https://a.example.com";
        const string originB = "https://b.example.com";
        const string originC = "https://c.example.com";
        const string originNew = "https://new.example.com";
        var provider = new MutableProvider();
        provider.Put("Cors:dev-local-ui:Origins:0", originA);
        provider.Put("Cors:dev-local-ui:Origins:1", originB);
        provider.Put("ReverseProxy:Routes:change:ClusterId", "backend");
        provider.Put("ReverseProxy:Routes:change:Match:Path", "/change/api/{**catch-all}");
        provider.Put("ReverseProxy:Routes:change:Metadata:Cors", "dev-local-ui");
        provider.Put("ReverseProxy:Routes:unruled:ClusterId", "backend");
        provider.Put("ReverseProxy:Routes:unruled:Match:Path", "/unruled/api/{**catch-all}");
        using var factory = CreateGateway(new Dictionary<string, string?>(), provider);
        var client = CreateClient(factory);
        var state = factory.Services.GetRequiredService<CheckedConfigProvider>();

        Assert.Equal([originA], await AllowOriginAsync(client, "/change/api/x", originA));
        Assert.Equal([originB], await AllowOriginAsync(client, "/change/api/x", originB));
        Assert.Empty(await AllowOriginAsync(client, "/change/api/x", originC));
        Assert.Empty(await AllowOriginAsync(client, "/unruled/api/x", originA));

        var before = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("Cors:dev-local-ui:Origins:1", originC);
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > before);

        Assert.Equal([originA], await AllowOriginAsync(client, "/change/api/x", originA));
        Assert.Empty(await AllowOriginAsync(client, "/change/api/x", originB));
        Assert.Equal([originC], await AllowOriginAsync(client, "/change/api/x", originC));

        before = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("ReverseProxy:Routes:unruled:Metadata:Cors", "Dev-Local-UI");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > before);

        Assert.Equal([originA], await AllowOriginAsync(client, "/unruled/api/x", originA));

        provider.Put("Cors:dev-local-ui:Origins:0", originNew);
        provider.Remove("Cors:dev-local-ui:Origins:1");
        provider.Put("ReverseProxy:Routes:bad:ClusterId", "missing");
        provider.Put("ReverseProxy:Routes:bad:Match:Path", "/bad/{**catch-all}");
        Reload(factory);
        await WaitUntilAsync(() => state.State.Refused is not null);

        Assert.Equal([originA], await AllowOriginAsync(client, "/change/api/x", originA));
        Assert.Empty(await AllowOriginAsync(client, "/change/api/x", originNew));
        Assert.Equal([originA], await AllowOriginAsync(client, "/unruled/api/x", originA));
    }

    [Fact]
    public async Task A_route_limited_to_get_still_answers_the_preflight()
    {
        var settings = new Dictionary<string, string?>();
        AddRule(settings, "dev", [Allowed]);
        AddRoute(settings, "get-only", "/get/api/{**catch-all}", "dev", method: "GET");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using var response = await client.SendAsync(Preflight("/get/api/x", Allowed, "GET"));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal([Allowed], HeaderValues(response, "Access-Control-Allow-Origin"));
        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Status_page_shows_the_cors_rule_name_and_none()
    {
        var settings = new Dictionary<string, string?>();
        AddRule(settings, "dev-local-ui", ["http://localhost:5173"]);
        AddRoute(settings, "local", "/local/api/{**catch-all}", "dev-local-ui");
        AddRoute(settings, "plain", "/plain/api/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        var status = await client.GetStringAsync("/gateway/status");

        Assert.Contains("<th>API key</th><th>CORS</th>", status);
        Assert.Contains("<td>dev-local-ui</td>", status);
        Assert.Contains("""<td class="unknown">none</td>""", status);
    }

    private WebApplicationFactory<Program> CreateGateway(
        Dictionary<string, string?> settings,
        MutableProvider? provider = null) =>
        new BehaviourGatewayFactory(backend.Address, settings).WithWebHostBuilder(builder =>
        {
            if (provider is not null)
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.Add(new MutableSource(provider)));
            }
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static async Task<string[]> AllowOriginAsync(HttpClient client, string path, string origin)
    {
        using var response = await client.SendAsync(Get(path, origin));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return HeaderValues(response, "Access-Control-Allow-Origin");
    }

    private static HttpRequestMessage Preflight(string path, string origin, string method = "PUT", string? headers = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", method);
        if (headers is not null)
        {
            request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", headers);
        }

        return request;
    }

    private static HttpRequestMessage Get(string path, string? origin = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        return request;
    }

    private static string[] HeaderValues(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values)
            ? values.ToArray()
            : [];

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values)
            ? string.Join(",", values)
            : null;

    private static bool HeaderListContains(string? value, string expected) =>
        value is not null
        && value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(expected, StringComparer.OrdinalIgnoreCase);

    private static bool HeaderListAllows(string? value, string expected) =>
        HeaderListContains(value, expected) || HeaderListContains(value, "*");

    private static void AddRule(
        Dictionary<string, string?> settings,
        string name,
        string[] origins,
        bool credentials = false,
        string[]? exposedHeaders = null)
    {
        for (var index = 0; index < origins.Length; index++)
        {
            settings[$"Cors:{name}:Origins:{index}"] = origins[index];
        }

        if (credentials)
        {
            settings[$"Cors:{name}:Credentials"] = "true";
        }

        if (exposedHeaders is not null)
        {
            for (var index = 0; index < exposedHeaders.Length; index++)
            {
                settings[$"Cors:{name}:ExposedHeaders:{index}"] = exposedHeaders[index];
            }
        }
    }

    private static void AddRoute(
        Dictionary<string, string?> settings,
        string id,
        string path,
        string? cors = null,
        string cluster = "backend",
        bool requireToken = false,
        bool requireApiKey = false,
        bool keepPrefix = false,
        string? method = null)
    {
        settings[$"ReverseProxy:Routes:{id}:ClusterId"] = cluster;
        settings[$"ReverseProxy:Routes:{id}:Match:Path"] = path;
        if (cors is not null)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:Cors"] = cors;
        }

        if (requireToken)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:RequireToken"] = "true";
        }

        if (requireApiKey)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:RequireApiKey"] = "true";
        }

        if (keepPrefix)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:KeepPrefix"] = "true";
        }

        if (method is not null)
        {
            settings[$"ReverseProxy:Routes:{id}:Match:Methods:0"] = method;
        }
    }

    private static void AddClient(
        Dictionary<string, string?> settings,
        string name,
        string key,
        string? route = null,
        string? requestsPerDay = null)
    {
        settings[$"Clients:{name}:Keys:0"] = ApiKey.Hash(key);
        if (route is not null)
        {
            settings[$"Clients:{name}:Routes:0"] = route;
        }

        if (requestsPerDay is not null)
        {
            settings[$"Clients:{name}:RequestsPerDay"] = requestsPerDay;
        }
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

    private sealed class MutableProvider : ConfigurationProvider
    {
        public void Put(string key, string? value) => Data[key] = value;

        public void Remove(string key) => Data.Remove(key);
    }

    private sealed class MutableSource(MutableProvider provider) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
    }
}
