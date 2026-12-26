using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zion.AppGateway;

namespace Zion.AppGateway.Tests;

public sealed class AdminHostTests
{
    private const string AdminHost = "admin.example.test";
    private const string AdminBase = "https://admin.example.test";
    private const string AppsBase = "https://apps.example.test";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Without_an_admin_host_nothing_changes(string? adminHost)
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("backend");
        using var gateway = new Gateway(temp.Dir, environment: "Production", services: Services("/shop/api", backend.Address), settings: Prod(adminHost, ApiKey.Hash(ApiKey.Create())));
        foreach (var address in new[] { AdminBase, AppsBase })
        {
            using var client = gateway.ClientFor(address);
            using var page = await GetAsync(client, "/gateway/admin");
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            using var app = await client.GetAsync("/dev/shop/api/x");
            Assert.Equal(HttpStatusCode.OK, app.StatusCode);
        }
        Assert.True(backend.Count > 0);
    }

    [Theory]
    [InlineData("https://admin.example.test", AdminHost)]
    [InlineData("https://admin.example.test", "ADMIN.Example.test")]
    [InlineData("https://admin.example.test:8443", AdminHost)]
    public async Task The_admin_page_stays_on_the_admin_host(string address, string adminHost)
    {
        var key = ApiKey.Create();
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, environment: "Production", settings: Prod(adminHost, ApiKey.Hash(key)));
        using var client = gateway.ClientFor(address);
        foreach (var (path, type) in new[] { ("/gateway/admin", "text/html"), ("/gateway/admin/admin.js", "text/javascript"), ("/gateway/admin/admin.css", "text/css") })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
        }
        using (var data = await GetAsync(client, "/gateway/admin/data")) Assert.Equal(HttpStatusCode.Unauthorized, data.StatusCode);
        using (var data = await GetAsync(client, "/gateway/admin/data", key)) Assert.Equal(HttpStatusCode.OK, data.StatusCode);
        using (var status = await client.GetAsync("/gateway/status")) Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        using (var health = await client.GetAsync("/healthz")) Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task The_root_of_the_admin_host_goes_to_the_admin_page()
    {
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, environment: "Production", settings: Prod(keyHash: ApiKey.Hash(ApiKey.Create())));
        using var client = gateway.ClientFor(AdminBase);
        using var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/gateway/admin", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task The_apps_are_not_on_the_admin_host()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("backend");
        using var gateway = new Gateway(temp.Dir, environment: "Production", services: Services("/shop/api", backend.Address), dev: CombinedRoutes(backend.Address), settings: Prod(keyHash: ApiKey.Hash(ApiKey.Create())));
        using var client = gateway.ClientFor(AdminBase);
        var paths = new[] { "/dev/shop/api/x", "/anything", "/dev/mock/x", "/dev/old/x", "/gateway/other", "/gateway/status/x", "/gateway/adminx", "/gateway/admin%2Fx", "/healthz/x", "/healthz//", "/gateway/status//" };
        foreach (var path in paths)
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.DoesNotContain("mocked", await response.Content.ReadAsStringAsync());
            Assert.Null(response.Headers.Location);
        }
        using (var post = await client.PostAsync("/dev/shop/api/x", new StringContent(""))) Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        using (var options = await client.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/dev/shop/api/x"))) Assert.Equal(HttpStatusCode.NotFound, options.StatusCode);
        Assert.Equal(0, backend.Count);
    }

    [Fact]
    public async Task The_app_mock_and_redirect_still_work_on_the_other_host()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("backend");
        using var gateway = new Gateway(temp.Dir, environment: "Production", services: Services("/shop/api", backend.Address), dev: CombinedRoutes(backend.Address), settings: Prod(keyHash: ApiKey.Hash(ApiKey.Create())));
        using var client = gateway.ClientFor(AppsBase);
        using (var app = await client.GetAsync("/dev/shop/api/x")) { Assert.Equal(HttpStatusCode.OK, app.StatusCode); Assert.Equal("backend", await app.Content.ReadAsStringAsync()); }
        using (var mock = await client.GetAsync("/dev/mock/x")) { Assert.Equal(HttpStatusCode.OK, mock.StatusCode); Assert.Equal("mocked", await mock.Content.ReadAsStringAsync()); }
        using (var redirect = await client.GetAsync("/dev/old/x")) { Assert.Equal(HttpStatusCode.Found, redirect.StatusCode); Assert.NotNull(redirect.Headers.Location); }
        Assert.True(backend.Count > 0);
    }

    [Fact]
    public async Task The_admin_host_has_no_apps_even_when_the_page_is_off()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("backend");
        using var gateway = new Gateway(temp.Dir, environment: "Production", services: Services("/shop/api", backend.Address), settings: Prod());
        using var admin = gateway.ClientFor(AdminBase);
        using (var app = await admin.GetAsync("/dev/shop/api/x")) Assert.Equal(HttpStatusCode.NotFound, app.StatusCode);
        using (var page = await admin.GetAsync("/gateway/admin")) { Assert.Equal(HttpStatusCode.NotFound, page.StatusCode); Assert.Contains("The admin page is off", await page.Content.ReadAsStringAsync()); }
        using var apps = gateway.ClientFor(AppsBase);
        using (var page = await apps.GetAsync("/gateway/admin")) { Assert.Equal(HttpStatusCode.NotFound, page.StatusCode); Assert.Contains("The admin page is off", await page.Content.ReadAsStringAsync()); }
        Assert.Equal(0, backend.Count);
    }

    [Fact]
    public async Task The_admin_page_is_not_served_on_the_other_host()
    {
        var key = ApiKey.Create();
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("backend");
        using var gateway = new Gateway(temp.Dir, environment: "Production", dev: CatchAllRoute(backend.Address), settings: Prod(keyHash: ApiKey.Hash(key)));
        using var client = gateway.ClientFor(AppsBase);
        var paths = new[] { "/gateway/admin", "/gateway/admin/admin.js", "/gateway/admin/admin.css", "/gateway/admin/data", "/gateway/admin/versions", "/gateway/admin/x" };
        foreach (var path in paths)
        {
            foreach (var withKey in new[] { false, true })
            {
                using var response = await GetAsync(client, path, withKey ? key : null);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                var text = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain(AdminHost, text);
                if (path != "/gateway/admin/x") Assert.Contains("The admin page isn't on this host name.", text);
                Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
                Assert.Contains("default-src 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
            }
        }
        Assert.Equal(0, backend.Count);
    }

    [Theory]
    [InlineData(null, "/dev/shop/api/")]
    [InlineData(AdminHost, null)]
    public async Task Open_links_never_lead_to_the_admin_host(string? adminHost, string? expected)
    {
        var key = ApiKey.Create();
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, environment: "Production", services: Services("/shop/api", "http://127.0.0.1:9/"), dev: RouteWithHost("http://127.0.0.1:9/", "own.example.test").Replace("/shop/api", "/own"), settings: Prod(adminHost, ApiKey.Hash(key)));
        using var client = gateway.ClientFor(AdminBase);
        using var response = await GetAsync(client, "/gateway/admin/data", key);
        using var data = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var links = data.RootElement.GetProperty("routes").EnumerateArray().ToDictionary(route => route.GetProperty("id").GetString()!, route => route.GetProperty("url").GetString());
        Assert.Equal(expected, links["dev-shop-api"]);
        Assert.StartsWith("//own.example.test/", links["x"]);
    }

    [Fact]
    public async Task A_forwarded_host_name_does_not_change_the_host()
    {
        var key = ApiKey.Create();
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("backend");
        using var gateway = new Gateway(temp.Dir, environment: "Production", services: Services("/shop/api", backend.Address), settings: Prod(keyHash: ApiKey.Hash(key)));
        using var apps = gateway.ClientFor(AppsBase);
        using var appsRequest = new HttpRequestMessage(HttpMethod.Get, "/gateway/admin/data");
        appsRequest.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key);
        appsRequest.Headers.TryAddWithoutValidation("X-Forwarded-Host", AdminHost);
        using var appsResponse = await apps.SendAsync(appsRequest);
        Assert.Equal(HttpStatusCode.NotFound, appsResponse.StatusCode);
        Assert.Contains("The admin page isn't on this host name.", await appsResponse.Content.ReadAsStringAsync());
        using var admin = gateway.ClientFor(AdminBase);
        using var adminRequest = new HttpRequestMessage(HttpMethod.Get, "/dev/shop/api/x");
        adminRequest.Headers.TryAddWithoutValidation("X-Forwarded-Host", "apps.example.test");
        using var adminResponse = await admin.SendAsync(adminRequest);
        Assert.Equal(HttpStatusCode.NotFound, adminResponse.StatusCode);
        Assert.Equal(0, backend.Count);
    }

    [Theory]
    [InlineData("https://admin.example.com")]
    [InlineData("admin.example.com/x")]
    [InlineData("admin.example.com:8443")]
    [InlineData("a b")]
    public void A_wrong_admin_host_stops_the_start(string value)
    {
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, environment: "Production", settings: new() { ["Gateway:AdminHost"] = value });
        var error = Assert.ThrowsAny<Exception>(() => gateway.Client).ToString();
        Assert.Contains($"Gateway:AdminHost is '{value}'. Use only the host name, without https://, a port or a path.", error);
    }

    [Theory]
    [InlineData("admin.example.com")]
    [InlineData("ADMIN.example.com")]
    [InlineData("admin.example.com:8443")]
    public void The_admin_host_name_cannot_be_used_by_a_gateway_host(string value)
    {
        using var temp = new TempFolder();
        var settings = new Dictionary<string, string?> { ["Gateway:AdminHost"] = "admin.example.com", ["Gateway:Hosts:dev"] = value, ["Gateway:Hosts:qa"] = "qa-gw.example.test" };
        using var gateway = new Gateway(temp.Dir, environment: "Production", settings: settings);
        var error = Assert.ThrowsAny<Exception>(() => gateway.Client).ToString();
        Assert.Contains("Gateway:Hosts:dev is '", error);
        Assert.Contains("', but Gateway:AdminHost keeps that name for the admin page.", error);
        if (value == "admin.example.com") Assert.Contains("Gateway:Hosts:dev is 'admin.example.com', but Gateway:AdminHost keeps that name for the admin page.", error);
    }

    [Fact]
    public async Task Host_mode_with_other_names_starts_and_serves_the_dev_app_on_its_host()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        var settings = Prod(keyHash: ApiKey.Hash(ApiKey.Create()));
        settings["Gateway:Hosts:dev"] = "dev-gw.example.test";
        settings["Gateway:Hosts:qa"] = "qa-gw.example.test";
        using var gateway = new Gateway(temp.Dir, environment: "Production", services: Services("/shop/api", backend.Address), settings: settings);
        using var dev = gateway.ClientFor("https://dev-gw.example.test");
        using (var response = await dev.GetAsync("/shop/api/x")) { Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Equal("ok", await response.Content.ReadAsStringAsync()); }
        using var admin = gateway.ClientFor(AdminBase);
        using (var response = await admin.GetAsync("/shop/api/x")) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(backend.Count > 0);
    }

    [Fact]
    public async Task A_route_with_the_admin_host_stops_the_start()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        using var gateway = new Gateway(temp.Dir, environment: "Production", dev: RouteWithHost(backend.Address, "admin.example.com"), settings: Prod(adminHost: "admin.example.com", keyHash: ApiKey.Hash(ApiKey.Create())));
        var error = Assert.ThrowsAny<Exception>(() => gateway.Client).ToString();
        Assert.Contains("Route 'x': 'admin.example.com' is only for the admin page (Gateway:AdminHost).", error);
    }

    [Fact]
    public async Task A_change_while_running_that_adds_a_route_with_the_admin_host_is_refused()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        using var gateway = new Gateway(temp.Dir, environment: "Development", dev: RouteFile(backend.Address), settings: Prod(adminHost: "admin.example.com"));
        using var client = gateway.ClientFor(AppsBase);
        using (var before = await client.GetAsync("/dev/shop/api/x")) Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        File.WriteAllText(Path.Combine(temp.Dir, "routes.dev.json"), RouteWithHost(backend.Address, "admin.example.com"));
        gateway.Reload();
        await WaitUntilAsync(() => gateway.Provider.State.Refused is not null);
        var refused = gateway.Provider.State.Refused!;
        Assert.Contains(refused.Problems, problem => problem.Contains("Route 'x': 'admin.example.com' is only for the admin page (Gateway:AdminHost).", StringComparison.Ordinal));
        using var still = await client.GetAsync("/dev/shop/api/x");
        Assert.Equal(HttpStatusCode.OK, still.StatusCode);
        Assert.Equal("ok", await still.Content.ReadAsStringAsync());
    }

    private static Dictionary<string, string?> Prod(string? adminHost = AdminHost, string? keyHash = null)
    {
        var settings = new Dictionary<string, string?> { ["Gateway:AllowedBackends:0"] = "127.0.0.1" };
        if (adminHost is not null) settings["Gateway:AdminHost"] = adminHost;
        if (keyHash is not null) settings["Gateway:AdminKeys:0"] = keyHash;
        return settings;
    }

    private static string Services(string path, string address) => """{"Services":{"shop-api":{"Path":"PATH","Backends":{"dev":"ADDRESS","qa":"ADDRESS"}}}}""".Replace("PATH", path).Replace("ADDRESS", address);

    private static string RouteFile(string address) => """{"ReverseProxy":{"Routes":{"dev-api":{"ClusterId":"c","Match":{"Path":"/shop/api/{**catch-all}"},"Metadata":{"Environment":"dev"}}},"Clusters":{"c":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}}}""".Replace("ADDRESS", address);

    private static string RouteWithHost(string address, string host) => """{"ReverseProxy":{"Routes":{"x":{"ClusterId":"c","Match":{"Path":"/shop/api/{**catch-all}","Hosts":["HOST"]},"Metadata":{"Environment":"dev"}}},"Clusters":{"c":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}}}""".Replace("HOST", host).Replace("ADDRESS", address);

    private static string CatchAllRoute(string address) => """{"ReverseProxy":{"Routes":{"everything":{"ClusterId":"everything","Match":{"Path":"/{**catch-all}"}}},"Clusters":{"everything":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}}}""".Replace("ADDRESS", address);

    private static string CombinedRoutes(string address) => """{"ReverseProxy":{"Routes":{"everything":{"ClusterId":"everything","Match":{"Path":"/{**catch-all}"}},"dev-mock":{"ClusterId":"dev-app","Match":{"Path":"/mock/{**catch-all}"},"Metadata":{"Environment":"dev","Mock":"sample"}}},"Clusters":{"everything":{"Destinations":{"d1":{"Address":"ADDRESS"}}},"dev-app":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}},"Mocks":{"sample":{"Body":"mocked"}},"Redirects":{"old":{"Environment":"dev","Path":"/old/{**catch-all}","Target":"/new/{**catch-all}"}}}""".Replace("ADDRESS", address);

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (key is not null) request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key);
        return await client.SendAsync(request);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("The expected state did not happen in 10 seconds.");
            await Task.Delay(50);
        }
    }

    private sealed class Gateway(string folder, string environment = "Development", string? services = null, string dev = "{}", Dictionary<string, string?>? settings = null) : WebApplicationFactory<Program>
    {
        private HttpClient? _client;
        public HttpClient Client => _client ??= ClientFor("https://localhost");
        public HttpClient ClientFor(string baseAddress) => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress), AllowAutoRedirect = false });
        public CheckedConfigProvider Provider => Services.GetRequiredService<CheckedConfigProvider>();
        public void Reload() => ((IConfigurationRoot)Services.GetRequiredService<IConfiguration>()).Reload();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            File.WriteAllText(Path.Combine(folder, "routes.dev.json"), dev);
            File.WriteAllText(Path.Combine(folder, "routes.qa.json"), "{}");
            if (services is not null) File.WriteAllText(Path.Combine(folder, ServiceList.FileName), services);
            builder.UseEnvironment(environment).UseContentRoot(folder).UseSetting(StoredRoutes.SecondsSetting, "1");
            if (settings is not null) foreach (var (key, value) in settings) builder.UseSetting(key, value ?? "");
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "zion-admin-" + Guid.NewGuid().ToString("N"));
        public TempFolder() => Directory.CreateDirectory(Dir);
        public void Dispose() { try { Directory.Delete(Dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    private sealed class FixedBackend : IAsyncDisposable
    {
        private readonly string _body;
        private WebApplication? _app;
        private int _count;
        private FixedBackend(string body) => _body = body;
        public string Address { get; private set; } = "";
        public int Count => Volatile.Read(ref _count);
        public static async Task<FixedBackend> StartAsync(string body)
        {
            var backend = new FixedBackend(body);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            ((IApplicationBuilder)app).Run(ctx => { Interlocked.Increment(ref backend._count); return ctx.Response.WriteAsync(backend._body); });
            await app.StartAsync();
            backend._app = app;
            backend.Address = app.Urls.First() + "/";
            return backend;
        }
        public ValueTask DisposeAsync() => _app is null ? ValueTask.CompletedTask : _app.DisposeAsync();
    }
}
