using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Zion.AppGateway.Tests;

public sealed class DisabledTests(CorsBackend backend, FakeKeycloak keycloak)
    : IClassFixture<CorsBackend>, IClassFixture<FakeKeycloak>
{
    private const string RoutePath = "/off/api/x";

    private const string Body = "This service is turned off at the gateway.";

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("HEAD")]
    public async Task A_turned_off_route_answers_503_for_every_method(string method)
    {
        using var factory = Gateway(Disabled(RoutePath));
        using var client = CreateClient(factory);
        using var request = new HttpRequestMessage(new HttpMethod(method), RoutePath);
        if (method == "POST")
        {
            request.Content = new StringContent("x");
        }
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(["no-store"], HeaderValues(response, "Cache-Control"));
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.Equal(Encoding.UTF8.GetByteCount(Body), response.Content.Headers.ContentLength);
        var body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(method == "HEAD" ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(Body), body);
    }

    [Fact]
    public async Task The_backend_gets_nothing()
    {
        using var factory = Gateway(Disabled(RoutePath));
        using var client = CreateClient(factory);
        var before = backend.Count;
        using var get = await client.GetAsync(RoutePath);
        using var post = await client.PostAsync(RoutePath, new StringContent("x"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, get.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, post.StatusCode);
        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Qa_turns_off_only_the_qa_route_of_a_service()
    {
        using var folder = new TempFolder();
        File.WriteAllText(Path.Combine(folder.Dir, "services.json"), ServicesJson(backend.Address));
        File.WriteAllText(Path.Combine(folder.Dir, "routes.dev.json"), "{}");
        File.WriteAllText(Path.Combine(folder.Dir, "routes.qa.json"), "{}");
        using var factory = new FileGateway(folder.Dir);
        using var client = CreateClient(factory);
        var before = backend.Count;
        using var qa = await client.GetAsync("/qa/shop/api/x");
        using var dev = await client.GetAsync("/dev/shop/api/x");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, qa.StatusCode);
        Assert.Equal(HttpStatusCode.OK, dev.StatusCode);
        Assert.Equal("method=GET", await dev.Content.ReadAsStringAsync());
        Assert.Equal(before + 1, backend.Count);
    }

    [Theory]
    [InlineData("false", null)]
    [InlineData("dev", "qa")]
    [InlineData("qa", "dev")]
    public async Task False_and_another_environment_leave_the_route_on(string value, string? environment)
    {
        using var factory = Gateway(Disabled(RoutePath, value, environment));
        using var client = CreateClient(factory);
        using var response = await client.GetAsync(environment is null ? RoutePath : $"/{environment}{RoutePath}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("method=GET", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("QA", "qa")]
    [InlineData("TRUE", "dev")]
    [InlineData("staging", "staging")]
    public async Task Own_environment_and_true_turn_the_route_off_in_any_case(string value, string environment)
    {
        using var factory = Gateway(Disabled(RoutePath, value, environment));
        using var client = CreateClient(factory);
        using var response = await client.GetAsync($"/{environment}{RoutePath}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Mock_and_cache_never_answer_a_turned_off_route()
    {
        var settings = Disabled(RoutePath);
        settings["Mocks:local:Body"] = "mocked";
        settings["ReverseProxy:Routes:off:Metadata:Mock"] = "local";
        settings["ReverseProxy:Routes:off:Metadata:CacheSeconds"] = "60";
        using var factory = Gateway(settings);
        using var client = CreateClient(factory);
        using var first = await client.GetAsync(RoutePath);
        using var second = await client.GetAsync(RoutePath);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
        Assert.Equal(Body, await first.Content.ReadAsStringAsync());
        Assert.Equal(Body, await second.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_bare_path_of_a_redirect_route_answers_503()
    {
        using var factory = Gateway(new Dictionary<string, string?> { ["ReverseProxy:Routes:ui:Metadata:Disabled"] = "true" });
        using var client = CreateClient(factory);
        using var response = await client.GetAsync("/shop/app");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task A_route_with_RequireToken_still_gives_401_without_a_token()
    {
        var settings = Disabled("/orders/api/{**catch-all}");
        settings["ReverseProxy:Routes:off:Metadata:Environment"] = "dev";
        settings["ReverseProxy:Routes:off:Metadata:RequireToken"] = "true";
        var auth = new Dictionary<string, string?>
        {
            ["Gateway:Auth:dev:Authority"] = keycloak.Authority("dev"),
            ["Gateway:Auth:dev:Audience"] = FakeKeycloak.Audience,
        };
        using var factory = new BehaviourGatewayFactory(backend.Address, settings).WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            foreach (var (key, value) in auth)
            {
                builder.UseSetting(key, value ?? "");
            }
        });
        using var client = CreateClient(factory);
        using var response = await client.GetAsync("/dev/orders/api/x");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_cors_rule_still_puts_its_headers_on_the_503()
    {
        const string origin = "https://app.example.com";
        var settings = Disabled(RoutePath);
        settings["Cors:dev:Origins:0"] = origin;
        settings["ReverseProxy:Routes:off:Metadata:Cors"] = "dev";
        using var factory = Gateway(settings);
        using var client = CreateClient(factory);
        using var request = new HttpRequestMessage(HttpMethod.Get, RoutePath);
        request.Headers.TryAddWithoutValidation("Origin", origin);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal([origin], HeaderValues(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public void A_wrong_value_stops_the_start_with_a_clear_message()
    {
        using var factory = Gateway(Disabled(RoutePath, "qs"));
        var exception = Record.Exception(() => CreateClient(factory));
        Assert.NotNull(exception);
        Assert.Contains("Route 'off': Metadata 'Disabled' is 'qs'. Use 'true', 'false', 'dev' or 'qa'.", exception!.ToString());
    }

    [Fact]
    public async Task Turning_a_route_off_and_on_applies_without_a_restart()
    {
        using var folder = new TempFolder();
        File.WriteAllText(Path.Combine(folder.Dir, "routes.dev.json"), RouteFile(backend.Address, "false"));
        File.WriteAllText(Path.Combine(folder.Dir, "routes.qa.json"), "{}");
        using var factory = new FileGateway(folder.Dir);
        using var client = CreateClient(factory);
        var provider = factory.Services.GetRequiredService<CheckedConfigProvider>();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/x")).StatusCode);
        var before = provider.State.InUseSince;
        await Task.Delay(20);
        File.WriteAllText(Path.Combine(folder.Dir, "routes.dev.json"), RouteFile(backend.Address, "true"));
        Reload(factory);
        await WaitUntilAsync(() => provider.State.InUseSince > before);
        using var off = await client.GetAsync("/api/x");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, off.StatusCode);
        before = provider.State.InUseSince;
        await Task.Delay(20);
        File.WriteAllText(Path.Combine(folder.Dir, "routes.dev.json"), RouteFile(backend.Address, "false"));
        Reload(factory);
        await WaitUntilAsync(() => provider.State.InUseSince > before);
        using var on = await client.GetAsync("/api/x");
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        Assert.Equal("method=GET", await on.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_status_page_says_turned_off()
    {
        using var factory = Gateway(new Dictionary<string, string?> { ["ReverseProxy:Routes:api:Metadata:Disabled"] = "true" });
        using var client = CreateClient(factory);
        var status = await client.GetStringAsync("/gateway/status");
        Assert.Contains("""<td class="bad">turned off</td>""", Row(status, "api"));
    }

    [Fact]
    public async Task The_admin_data_has_disabled_true_and_false()
    {
        var settings = Disabled(RoutePath, "dev", "qa");
        settings["ReverseProxy:Routes:api:Metadata:Disabled"] = "true";
        using var factory = new BehaviourGatewayFactory(backend.Address, settings)
            .WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        using var client = CreateClient(factory);
        var data = JsonNode.Parse(await client.GetStringAsync("/gateway/admin/data"))!;
        var routes = data["routes"]!.AsArray()
            .ToDictionary(route => route!["id"]!.GetValue<string>(), route => route!["disabled"]!.GetValue<bool>());
        Assert.True(routes["api"]);
        Assert.False(routes["ui"]);
        Assert.False(routes["off"]);
    }

    private WebApplicationFactory<Program> Gateway(Dictionary<string, string?> settings) =>
        new BehaviourGatewayFactory(backend.Address, settings);

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static Dictionary<string, string?> Disabled(string path, string value = "true", string? environment = null)
    {
        var settings = new Dictionary<string, string?> { ["ReverseProxy:Routes:off:ClusterId"] = "backend", ["ReverseProxy:Routes:off:Match:Path"] = path, ["ReverseProxy:Routes:off:Metadata:Disabled"] = value };
        if (environment is not null)
        {
            settings["ReverseProxy:Routes:off:Metadata:Environment"] = environment;
        }
        return settings;
    }

    private static string ServicesJson(string address) =>
        """{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"ADDRESS","qa":"ADDRESS"},"Metadata":{"Disabled":"qa"}}}}""".Replace("ADDRESS", address);

    private static string RouteFile(string address, string disabled) =>
        """{"ReverseProxy":{"Routes":{"api":{"ClusterId":"api","Match":{"Path":"/api/{**catch-all}"},"Metadata":{"Disabled":"DISABLED"}}},"Clusters":{"api":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}}}""".Replace("ADDRESS", address).Replace("DISABLED", disabled);

    private static string[] HeaderValues(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.ToArray() : [];

    private static string Row(string html, string routeId)
    {
        var start = html.IndexOf($"<tr><td><code>{routeId}</code></td>", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No row for route {routeId}.");
        var end = html.IndexOf("</tr>", start, StringComparison.Ordinal);
        return html[start..end];
    }

    private static void Reload(WebApplicationFactory<Program> factory) =>
        ((IConfigurationRoot)factory.Services.GetRequiredService<IConfiguration>()).Reload();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.True(condition(), "The expected state did not happen in time.");
    }

    private sealed class FileGateway(string folder) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseEnvironment("Test").UseContentRoot(folder);
    }

    private sealed class TempFolder : IDisposable
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("zion-disabled-").FullName;
        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
