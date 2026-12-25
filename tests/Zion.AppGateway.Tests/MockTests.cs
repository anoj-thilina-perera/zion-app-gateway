using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Zion.AppGateway.Tests;

/// <summary>Tests mock responses on routes end to end.</summary>
public sealed class MockTests(CorsBackend backend, FakeKeycloak keycloak) : IClassFixture<CorsBackend>, IClassFixture<FakeKeycloak>
{
    [Fact]
    public async Task Requests_get_the_mock_response_and_the_backend_gets_none()
    {
        const string body = """[{"id":1,"paid":true},{"id":2,"paid":false}]""";
        var settings = new Dictionary<string, string?>();
        settings["Mocks:orders-list:Headers:X-Total-Count"] = "2";
        settings["Mocks:orders-list:Body"] = body;
        AddRoute(settings, "orders", "/orders/api/{**catch-all}", "orders-list");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        HttpRequestMessage[] requests =
        [
            new HttpRequestMessage(HttpMethod.Get, "/orders/api/list"),
            new HttpRequestMessage(HttpMethod.Get, "/orders/api/orders/42/items"),
            new HttpRequestMessage(HttpMethod.Post, "/orders/api/orders") { Content = new StringContent("""{"id":9}""") },
        ];
        foreach (var request in requests)
        {
            using (request)
            using (var response = await client.SendAsync(request))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(Encoding.UTF8.GetBytes(body), await response.Content.ReadAsByteArrayAsync());
                Assert.Equal(["2"], HeaderValues(response, "X-Total-Count"));
                Assert.Equal(["no-store"], HeaderValues(response, "Cache-Control"));
                Assert.Equal(["orders-list"], HeaderValues(response, "X-Gateway-Mock"));
            }
        }

        Assert.Equal(before, backend.Count);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData("201", HttpStatusCode.Created)]
    [InlineData("204", HttpStatusCode.NoContent)]
    [InlineData("404", HttpStatusCode.NotFound)]
    [InlineData("500", HttpStatusCode.InternalServerError)]
    [InlineData("503", HttpStatusCode.ServiceUnavailable)]
    public async Task Status_is_used_or_defaults_to_200(string? status, HttpStatusCode expected)
    {
        var settings = new Dictionary<string, string?>();
        if (status is not null)
        {
            settings["Mocks:answer:Status"] = status;
        }

        if (expected != HttpStatusCode.NoContent)
        {
            settings["Mocks:answer:Body"] = "ok";
        }

        AddRoute(settings, "answer", "/answer/api/{**catch-all}", "answer");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var response = await client.GetAsync("/answer/api/x");

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Content_type_follows_the_body_and_explicit_headers_win()
    {
        var settings = new Dictionary<string, string?>();
        settings["Mocks:json:Body"] = """{"ok":true}""";
        settings["Mocks:text:Body"] = "café";
        settings["Mocks:empty:Status"] = "200";
        settings["Mocks:headers:Body"] = """{"ok":true}""";
        settings["Mocks:headers:Headers:Content-Type"] = "application/vnd.test+json";
        settings["Mocks:headers:Headers:Cache-Control"] = "public, max-age=60";
        AddRoute(settings, "json", "/json/api/{**catch-all}", "json");
        AddRoute(settings, "text", "/text/api/{**catch-all}", "text");
        AddRoute(settings, "empty", "/empty/api/{**catch-all}", "empty");
        AddRoute(settings, "headers", "/headers/api/{**catch-all}", "headers");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using (var json = await client.GetAsync("/json/api/x"))
        {
            Assert.Equal(HttpStatusCode.OK, json.StatusCode);
            Assert.Equal("application/json", json.Content.Headers.ContentType?.MediaType);
            Assert.Null(json.Content.Headers.ContentType?.CharSet);
            Assert.Equal("""{"ok":true}""", await json.Content.ReadAsStringAsync());
        }

        using (var text = await client.GetAsync("/text/api/x"))
        {
            Assert.Equal(HttpStatusCode.OK, text.StatusCode);
            Assert.Equal("text/plain", text.Content.Headers.ContentType?.MediaType);
            Assert.Equal("utf-8", text.Content.Headers.ContentType?.CharSet);
            Assert.Equal(Encoding.UTF8.GetBytes("café"), await text.Content.ReadAsByteArrayAsync());
            Assert.Equal("café", await text.Content.ReadAsStringAsync());
        }

        using (var empty = await client.GetAsync("/empty/api/x"))
        {
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            Assert.Null(empty.Content.Headers.ContentType);
            Assert.Empty(await empty.Content.ReadAsByteArrayAsync());
        }

        using (var headers = await client.GetAsync("/headers/api/x"))
        {
            Assert.Equal(HttpStatusCode.OK, headers.StatusCode);
            Assert.Equal("application/vnd.test+json", headers.Content.Headers.ContentType?.MediaType);
            var cache = Header(headers, "Cache-Control");
            Assert.NotNull(cache);
            Assert.Contains("public", cache);
            Assert.Contains("max-age=60", cache);
        }

        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Upper_and_lower_case_in_the_name_make_no_difference_and_the_length_is_sent()
    {
        var settings = new Dictionary<string, string?>();
        settings["Mocks:orders-list:Body"] = "café";
        AddRoute(settings, "orders", "/orders/api/{**catch-all}", "Orders-List");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        // Only the headers are read, because HttpClient fills in the length once it has the body.
        using var response = await client.GetAsync("/orders/api/x", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(5, response.Content.Headers.ContentLength);
        Assert.Equal("café", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_route_without_a_cluster_answers()
    {
        var settings = new Dictionary<string, string?>();
        settings["Mocks:local:Body"] = "local answer";
        AddRoute(settings, "local", "/local/api/{**catch-all}", "local", cluster: null);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using var response = await client.GetAsync("/local/api/x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("local answer", await response.Content.ReadAsStringAsync());
        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Only_the_matching_method_call_is_mocked()
    {
        var settings = new Dictionary<string, string?>();
        settings["Mocks:list:Body"] = "mocked";
        settings["ReverseProxy:Routes:list:Match:Methods:0"] = "GET";
        AddRoute(settings, "list", "/orders/api/list", "list");
        AddRoute(settings, "rest", "/orders/api/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using (var mocked = await client.GetAsync("/orders/api/list"))
        {
            Assert.Equal(HttpStatusCode.OK, mocked.StatusCode);
            Assert.Equal("mocked", await mocked.Content.ReadAsStringAsync());
        }

        Assert.Equal(before, backend.Count);
        using (var post = await client.PostAsync("/orders/api/list", new StringContent("x")))
        {
            Assert.Equal(HttpStatusCode.OK, post.StatusCode);
            Assert.Equal("method=POST", await post.Content.ReadAsStringAsync());
        }

        using (var other = await client.GetAsync("/orders/api/other"))
        {
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);
            Assert.Equal("method=GET", await other.Content.ReadAsStringAsync());
        }

        Assert.Equal(before + 2, backend.Count);
    }

    [Fact]
    public async Task Mock_response_needs_a_valid_token_when_the_route_requires_one()
    {
        var settings = new Dictionary<string, string?>();
        settings["Mocks:orders-list:Body"] = "mocked";
        AddRoute(settings, "orders", "/orders/api/{**catch-all}", "orders-list");
        settings["ReverseProxy:Routes:orders:Metadata:Environment"] = "dev";
        settings["ReverseProxy:Routes:orders:Metadata:RequireToken"] = "true";
        var auth = new Dictionary<string, string?>
        {
            ["Gateway:Auth:dev:Authority"] = keycloak.Authority("dev"),
            ["Gateway:Auth:dev:Audience"] = FakeKeycloak.Audience,
        };
        using var factory = CreateGateway(settings, auth);
        var client = CreateClient(factory);
        var before = backend.Count;

        using (var withoutToken = await client.GetAsync("/dev/orders/api/x"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, withoutToken.StatusCode);
        }

        using var withToken = new HttpRequestMessage(HttpMethod.Get, "/dev/orders/api/x");
        withToken.Headers.Authorization = new AuthenticationHeaderValue("Bearer", keycloak.CreateToken("dev", FakeKeycloak.Audience));
        using (var response = await client.SendAsync(withToken))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("mocked", await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Mock_response_needs_an_api_key_and_counts_towards_the_limit()
    {
        var key = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        settings["Mocks:orders-list:Body"] = "mocked";
        AddRoute(settings, "orders", "/orders/api/{**catch-all}", "orders-list");
        settings["ReverseProxy:Routes:orders:Metadata:RequireApiKey"] = "true";
        settings["Clients:limited:Keys:0"] = ApiKey.Hash(key);
        settings["Clients:limited:RequestsPerDay"] = "1";
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using (var withoutKey = await client.GetAsync("/orders/api/x"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, withoutKey.StatusCode);
        }

        using (var first = KeyedGet("/orders/api/x", key))
        using (var response = await client.SendAsync(first))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("mocked", await response.Content.ReadAsStringAsync());
        }

        using (var second = KeyedGet("/orders/api/x", key))
        using (var limited = await client.SendAsync(second))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        }

        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Mock_response_works_with_a_cors_rule()
    {
        const string origin = "https://app.example.com";
        var settings = new Dictionary<string, string?>();
        settings["Cors:dev:Origins:0"] = origin;
        settings["Mocks:orders-list:Body"] = "mocked";
        AddRoute(settings, "orders", "/orders/api/{**catch-all}", "orders-list");
        settings["ReverseProxy:Routes:orders:Metadata:Cors"] = "dev";
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/orders/api/x");
        preflight.Headers.TryAddWithoutValidation("Origin", origin);
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
        using (var response = await client.SendAsync(preflight))
        {
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.Equal([origin], HeaderValues(response, "Access-Control-Allow-Origin"));
        }

        using (var get = Get("/orders/api/x", origin))
        using (var response = await client.SendAsync(get))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal([origin], HeaderValues(response, "Access-Control-Allow-Origin"));
            Assert.Equal("mocked", await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Redirect_bare_path_still_answers_for_a_mocked_route()
    {
        var settings = new Dictionary<string, string?>();
        settings["Mocks:orders-list:Body"] = "mocked";
        AddRoute(settings, "orders", "/orders/api/{**catch-all}", "orders-list");
        settings["ReverseProxy:Routes:orders:Metadata:RedirectBarePath"] = "true";
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using var response = await client.GetAsync("/orders/api");

        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.EndsWith("/orders/api/", response.Headers.Location?.ToString());
        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Changes_apply_without_a_restart_and_refused_changes_keep_the_old_mock()
    {
        var provider = new MutableProvider();
        provider.Put("ReverseProxy:Routes:orders:ClusterId", "backend");
        provider.Put("ReverseProxy:Routes:orders:Match:Path", "/orders/api/{**catch-all}");
        provider.Put("ReverseProxy:Routes:orders:Metadata:Mock", "orders-list");
        provider.Put("Mocks:orders-list:Body", "first");
        using var factory = CreateGateway(new Dictionary<string, string?>(), provider: provider);
        var client = CreateClient(factory);
        var state = factory.Services.GetRequiredService<CheckedConfigProvider>();
        var before = backend.Count;

        Assert.Equal("first", await client.GetStringAsync("/orders/api/x"));
        Assert.Equal(before, backend.Count);

        var previous = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("Mocks:orders-list:Body", "second");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > previous);
        Assert.Equal("second", await client.GetStringAsync("/orders/api/x"));
        Assert.Equal(before, backend.Count);

        previous = state.State.InUseSince;
        await Task.Delay(20);
        provider.Remove("ReverseProxy:Routes:orders:Metadata:Mock");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > previous);
        Assert.Equal("method=GET", await client.GetStringAsync("/orders/api/x"));
        Assert.Equal(before + 1, backend.Count);

        previous = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("ReverseProxy:Routes:orders:Metadata:Mock", "orders-list");
        provider.Put("Mocks:orders-list:Body", "third");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > previous);
        Assert.Equal("third", await client.GetStringAsync("/orders/api/x"));

        provider.Put("Mocks:orders-list:Body", "fourth");
        provider.Put("ReverseProxy:Routes:bad:ClusterId", "missing");
        provider.Put("ReverseProxy:Routes:bad:Match:Path", "/bad/{**catch-all}");
        Reload(factory);
        await WaitUntilAsync(() => state.State.Refused is not null);
        Assert.Equal("third", await client.GetStringAsync("/orders/api/x"));
        Assert.Equal(before + 1, backend.Count);
    }

    [Fact]
    public async Task Clearing_the_mocks_answers_503_and_never_reaches_the_backend()
    {
        var settings = new Dictionary<string, string?>();
        settings["Mocks:orders-list:Body"] = "mocked";
        AddRoute(settings, "orders", "/orders/api/{**catch-all}", "orders-list");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        Assert.Equal("mocked", await client.GetStringAsync("/orders/api/x"));
        factory.Services.GetRequiredService<MockResponses>().Use([]);
        using var response = await client.GetAsync("/orders/api/x");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Status_page_shows_the_mock_name_instead_of_the_cluster()
    {
        var settings = new Dictionary<string, string?>();
        settings["Mocks:orders-list:Body"] = "mocked";
        AddRoute(settings, "mocked", "/mocked/api/{**catch-all}", "orders-list");
        AddRoute(settings, "plain", "/plain/api/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        var status = await client.GetStringAsync("/gateway/status");

        Assert.Contains("""<td class="unknown">mock <code>orders-list</code></td>""", Row(status, "mocked"));
        Assert.Contains("<td><code>backend</code></td>", Row(status, "plain"));
    }

    private WebApplicationFactory<Program> CreateGateway(
        Dictionary<string, string?> settings,
        Dictionary<string, string?>? hostSettings = null,
        MutableProvider? provider = null) =>
        new BehaviourGatewayFactory(backend.Address, settings).WithWebHostBuilder(builder =>
        {
            if (hostSettings is not null)
            {
                builder.UseEnvironment("Development");
                foreach (var (key, value) in hostSettings)
                {
                    builder.UseSetting(key, value ?? "");
                }
            }

            if (provider is not null)
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.Add(new MutableSource(provider)));
            }
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static void AddRoute(
        Dictionary<string, string?> settings,
        string id,
        string path,
        string? mock = null,
        string? cluster = "backend")
    {
        if (cluster is not null)
        {
            settings[$"ReverseProxy:Routes:{id}:ClusterId"] = cluster;
        }

        settings[$"ReverseProxy:Routes:{id}:Match:Path"] = path;
        if (mock is not null)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:Mock"] = mock;
        }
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

    private static HttpRequestMessage KeyedGet(string path, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Api-Key", key);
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

    private static string Row(string html, string routeId)
    {
        var start = html.IndexOf($"<tr><td><code>{routeId}</code></td>", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No row for route {routeId}.");
        var end = html.IndexOf("</tr>", start, StringComparison.Ordinal);
        return html[start..end];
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
