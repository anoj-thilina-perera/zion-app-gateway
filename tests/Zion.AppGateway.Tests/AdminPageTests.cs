using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zion.AppGateway;

namespace Zion.AppGateway.Tests;

public sealed class AdminPageTests
{
    [Fact]
    public async Task Production_without_a_key_turns_the_whole_page_off()
    {
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, "Production");
        using var client = gateway.Client;
        foreach (var path in new[] { "/gateway/admin", "/gateway/admin/admin.js", "/gateway/admin/data", "/gateway/admin/versions" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Contains("The admin page is off", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Development_without_a_key_allows_page_and_data()
    {
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, "Development");
        using var client = gateway.Client;
        await AssertStatusAsync(client, "/gateway/admin", null, HttpStatusCode.OK);
        await AssertStatusAsync(client, "/gateway/admin/data", null, HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task With_keys_the_page_files_are_public_and_data_needs_a_key(string environment)
    {
        var key = ApiKey.Create();
        var second = ApiKey.Create();
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, environment, settings: Keys(ApiKey.Hash(key), ApiKey.Hash(second)));
        using var client = gateway.Client;
        await AssertContentAsync(client, "/gateway/admin", "text/html");
        await AssertContentAsync(client, "/gateway/admin/admin.js", "text/javascript");
        await AssertContentAsync(client, "/gateway/admin/admin.css", "text/css");
        foreach (var path in new[] { "/gateway/admin/data", "/gateway/admin/versions", "/gateway/admin/versions/0001" })
        {
            await AssertRefusedAsync(client, path, null, HttpStatusCode.Unauthorized, "Enter the admin key.");
            await AssertRefusedAsync(client, path, "not-the-key", HttpStatusCode.Unauthorized, "This key isn't valid.");
        }
        await AssertStatusAsync(client, "/gateway/admin/data", key, HttpStatusCode.OK);
        await AssertStatusAsync(client, "/gateway/admin/data", second, HttpStatusCode.OK);
        await AssertStatusAsync(client, "/gateway/admin/versions", key, HttpStatusCode.OK);
        await AssertStatusAsync(client, "/gateway/admin/versions/0001", key, HttpStatusCode.NotFound);
        await AssertStatusAsync(client, "/gateway/admin/data", ApiKey.Hash(key), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Production_over_http_refuses_data_even_with_the_right_key()
    {
        var key = ApiKey.Create();
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, "Production", settings: Keys(ApiKey.Hash(key)));
        using var client = gateway.ClientFor("http://localhost");
        using var response = await GetAsync(client, "/gateway/admin/data", key);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("https", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Every_admin_answer_has_the_protective_headers()
    {
        var key = ApiKey.Create();
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, "Production", settings: Keys(ApiKey.Hash(key)));
        using var client = gateway.Client;
        using var ok = await client.GetAsync("/gateway/admin");
        using var unauthorized = await client.GetAsync("/gateway/admin/data");
        using var notFound = await GetAsync(client, "/gateway/admin/versions/0001", key);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        foreach (var response in new[] { ok, unauthorized, notFound })
        {
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
            var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("default-src 'none'", csp);
            Assert.Contains("frame-ancestors 'none'", csp);
            Assert.DoesNotContain("unsafe", csp);
        }
    }

    [Fact]
    public async Task A_route_for_every_path_gets_no_request_under_admin()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("backend");
        using (var gateway = new Gateway(temp.Dir, "Development", dev: CatchAllRoute(backend.Address)))
        using (var client = gateway.Client)
        {
            await AssertStatusAsync(client, "/gateway/admin/other", null, HttpStatusCode.NotFound);
            using var post = await client.PostAsync("/gateway/admin/data", new StringContent(""));
            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        }
        using (var gateway = new Gateway(temp.Dir, "Production", dev: CatchAllRoute(backend.Address), settings: new() { ["Gateway:AllowedBackends:0"] = "127.0.0.1" }))
        using (var client = gateway.Client)
        {
            await AssertStatusAsync(client, "/gateway/admin/data", null, HttpStatusCode.NotFound);
        }
        Assert.Equal(0, backend.Count);
    }

    [Fact]
    public void Wrong_admin_key_settings_stop_the_start()
    {
        var key = ApiKey.Create();
        using var temp = new TempFolder();
        using (var gateway = new Gateway(temp.Dir, "Production", settings: Keys(key)))
        {
            var message = Assert.ThrowsAny<Exception>(() => gateway.Client).ToString();
            Assert.Contains("is not a hash", message);
            Assert.DoesNotContain(key, message);
        }
        using (var gateway = new Gateway(temp.Dir, "Production", settings: new() { ["Gateway:AdminKeys"] = "one-key" }))
        {
            Assert.Contains("must be a list", Assert.ThrowsAny<Exception>(() => gateway.Client).ToString());
        }
    }

    [Fact]
    public async Task Data_page_shows_the_services_routes_clusters_clients_traffic_and_config()
    {
        using var temp = new TempFolder();
        await using var dev = await FixedBackend.StartAsync("dev");
        await using var qa1 = await FixedBackend.StartAsync("qa1");
        await using var qa2 = await FixedBackend.StartAsync("qa2");
        var clientHash = ApiKey.Hash(ApiKey.Create());
        using var gateway = new Gateway(
            temp.Dir,
            "Development",
            services: ServicesWithTwoAddresses("/shop/api", dev.Address, qa1.Address, qa2.Address, "\"RequireApiKey\": \"true\""),
            dev: DataRoutes(dev.Address, clientHash));
        using var client = gateway.Client;
        for (var i = 0; i < 2; i++)
        {
            using var mock = await client.GetAsync("/dev/mock/x");
            Assert.Equal(HttpStatusCode.OK, mock.StatusCode);
            Assert.Equal("mocked", await mock.Content.ReadAsStringAsync());
        }
        var text = await client.GetStringAsync("/gateway/admin/data");
        Assert.DoesNotContain(clientHash, text, StringComparison.OrdinalIgnoreCase);
        var data = JsonNode.Parse(text)!;
        var service = Assert.Single(data["services"]!.AsArray())!;
        Assert.Equal("shop-api", service["name"]!.GetValue<string>());
        Assert.Equal("/shop/api", service["path"]!.GetValue<string>());
        Assert.Equal("dev-shop-api", service["routes"]!["dev"]!.GetValue<string>());
        Assert.Equal("qa-shop-api", service["routes"]!["qa"]!.GetValue<string>());
        AssertRoute(data, "dev-shop-api", "shop-api", "/dev/shop/api/{**catch-all}", "/dev/shop/api/", "yes");
        AssertRoute(data, "qa-shop-api", "shop-api", "/qa/shop/api/{**catch-all}", "/qa/shop/api/", "noClient");
        AssertRoute(data, "dev-mock", null, "/dev/mock/{**catch-all}", "/dev/mock/", "no");
        AssertRoute(data, "dev-post", null, "/dev/post/{**catch-all}", null, "no");
        AssertRoute(data, "dev-split", null, "/dev/split/{**catch-all}", "/dev/split/", "no");
        Assert.Equal("sample", Find(data, "routes", "dev-mock")["mock"]!.GetValue<string>());
        var splitRoute = Find(data, "routes", "dev-split");
        Assert.Equal("dev-split-b", splitRoute["split"]!["cluster"]!.GetValue<string>());
        Assert.Equal(50, splitRoute["split"]!["percent"]!.GetValue<int>());
        Assert.Equal(dev.Address, Assert.Single(Find(data, "clusters", "dev-shop-api")["backends"]!.AsArray())!["address"]!.GetValue<string>());
        Assert.Equal(
            new[] { qa1.Address, qa2.Address },
            Find(data, "clusters", "qa-shop-api")["backends"]!.AsArray().Select(item => item!["address"]!.GetValue<string>()).ToArray());
        Assert.True(Find(data, "clusters", "dev-split-a")["sticky"]!.GetValue<bool>());
        Assert.Equal("old", Assert.Single(data["redirects"]!.AsArray())!["id"]!.GetValue<string>());
        var shopClient = Assert.Single(data["clients"]!.AsArray())!;
        Assert.Equal("shop-client", shopClient["name"]!.GetValue<string>());
        Assert.Equal(60, shopClient["requestsPerMinute"]!.GetValue<int>());
        var traffic = data["traffic"]!.AsArray().Single(row =>
            row!["route"]!.GetValue<string>() == "dev-mock" && row["answeredBy"]!.GetValue<string>() == "mock")!;
        Assert.Equal(2, traffic["requests"]!.GetValue<int>());
        var config = data["config"]!;
        Assert.Equal("deployment", config["from"]!.GetValue<string>());
        Assert.True(config.AsObject().ContainsKey("version"));
        Assert.Null(config["version"]);
        Assert.True(config.AsObject().ContainsKey("refused"));
        Assert.Null(config["refused"]);
    }

    [Fact]
    public async Task Host_mode_keeps_the_production_path_and_puts_the_host_in_the_url()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        using var gateway = new Gateway(
            temp.Dir,
            "Development",
            services: Services("/shop/api", backend.Address, backend.Address),
            settings: new() { ["Gateway:Hosts:dev"] = "dev-gw.example.test", ["Gateway:Hosts:qa"] = "qa-gw.example.test" });
        using var client = gateway.Client;
        var data = JsonNode.Parse(await client.GetStringAsync("/gateway/admin/data"))!;
        Assert.Equal("/shop/api", Assert.Single(data["services"]!.AsArray())!["path"]!.GetValue<string>());
        Assert.Equal("//dev-gw.example.test/shop/api/", Find(data, "routes", "dev-shop-api")["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_refused_change_while_running_is_shown_and_the_old_routes_stay()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        using var gateway = new Gateway(temp.Dir, "Development", services: Services("/shop/api", backend.Address, backend.Address));
        using var client = gateway.Client;
        File.WriteAllText(Path.Combine(temp.Dir, ServiceList.FileName), Services("/shop/api/", backend.Address, backend.Address));
        gateway.Reload();
        await WaitUntilAsync(() => gateway.Provider.State.Refused is not null);
        var data = JsonNode.Parse(await client.GetStringAsync("/gateway/admin/data"))!;
        var problems = data["config"]!["refused"]!["problems"]!.AsArray().Select(problem => problem!.GetValue<string>()).ToList();
        Assert.Contains(problems, problem => problem.Contains("Service 'shop-api'", StringComparison.Ordinal));
        var routes = data["routes"]!.AsArray().Select(route => route!["id"]!.GetValue<string>()).ToList();
        Assert.Contains("dev-shop-api", routes);
        Assert.Contains("qa-shop-api", routes);
    }

    [Fact]
    public async Task Admin_data_never_contains_the_hash_of_a_client_key()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        var clientHash = ApiKey.Hash(ApiKey.Create());
        using var gateway = new Gateway(
            temp.Dir,
            "Development",
            services: Services("/shop/api", backend.Address, backend.Address, "\"RequireApiKey\": \"true\""),
            dev: ClientRouteFile(clientHash));
        using var client = gateway.Client;
        var text = await client.GetStringAsync("/gateway/admin/data");
        Assert.Contains("shop-client", text);
        Assert.DoesNotContain(clientHash, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Versions_without_storage_are_off()
    {
        using var temp = new TempFolder();
        using var gateway = new Gateway(temp.Dir, "Development");
        using var client = gateway.Client;
        using var response = await client.GetAsync("/gateway/admin/versions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"isOn\":false}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Versions_with_storage_show_current_newest_first_notes_files_and_404_for_bad_names()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        var storage = Path.Combine(temp.Dir, "storage");
        var copy = Path.Combine(temp.Dir, "copy");
        var store = new RouteStore(storage);
        var files = Files(RouteFile("dev", "dev-api", backend.Address), RouteFile("qa", "qa-api", backend.Address));
        store.Add(files, "first note");
        store.Use(store.Add(files, "second note"));
        using var gateway = new Gateway(temp.Dir, "Development", routesFolder: storage, copyFolder: copy);
        using var client = gateway.Client;
        var data = JsonNode.Parse(await client.GetStringAsync("/gateway/admin/versions"))!;
        Assert.True(data["isOn"]!.GetValue<bool>());
        Assert.Equal("0002", data["current"]!.GetValue<string>());
        var versions = data["versions"]!.AsArray();
        Assert.Equal(2, versions.Count);
        Assert.Equal("0002", versions[0]!["name"]!.GetValue<string>());
        Assert.Equal("second note", versions[0]!["note"]!.GetValue<string>());
        Assert.Equal("0001", versions[1]!["name"]!.GetValue<string>());
        Assert.Equal("first note", versions[1]!["note"]!.GetValue<string>());
        var version = JsonNode.Parse(await client.GetStringAsync("/gateway/admin/versions/0001"))!;
        Assert.Equal("0001", version["name"]!.GetValue<string>());
        Assert.Equal(RouteFile("dev", "dev-api", backend.Address), version["files"]!["routes.dev.json"]!.GetValue<string>());
        Assert.Equal(RouteFile("qa", "qa-api", backend.Address), version["files"]!["routes.qa.json"]!.GetValue<string>());
        // As while a version is being written: the folder is there, but nobody may read it yet.
        var unfinished = Directory.CreateDirectory(Path.Combine(storage, "versions", "new-1")).FullName;
        File.WriteAllText(Path.Combine(unfinished, "routes.dev.json"), "{}");
        File.WriteAllText(Path.Combine(unfinished, "routes.qa.json"), "{}");
        foreach (var name in new[] { "0009", "1", "..%2F..%2Fcurrent", "current", "new-1" })
        {
            using var bad = await client.GetAsync($"/gateway/admin/versions/{name}");
            Assert.Equal(HttpStatusCode.NotFound, bad.StatusCode);
        }
    }

    [Fact]
    public async Task Deleted_storage_makes_versions_give_503_while_data_still_works()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        var storage = Path.Combine(temp.Dir, "storage");
        var copy = Path.Combine(temp.Dir, "copy");
        var store = new RouteStore(storage);
        store.Use(store.Add(Files(RouteFile("dev", "dev-api", backend.Address), RouteFile("qa", "qa-api", backend.Address)), null));
        using var gateway = new Gateway(temp.Dir, "Development", routesFolder: storage, copyFolder: copy);
        using var client = gateway.Client;
        await AssertStatusAsync(client, "/gateway/admin/versions", null, HttpStatusCode.OK);
        Directory.Delete(storage, recursive: true);
        using (var versions = await client.GetAsync("/gateway/admin/versions"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, versions.StatusCode);
            Assert.Contains("can't be used", await versions.Content.ReadAsStringAsync());
        }
        await AssertStatusAsync(client, "/gateway/admin/data", null, HttpStatusCode.OK);
    }

    [Fact]
    public async Task Service_written_by_hand_on_a_route_is_not_taken_for_a_service()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        using var gateway = new Gateway(temp.Dir, "Development", dev: ServiceMetadataRoute(backend.Address));
        using var client = gateway.Client;

        var data = JsonNode.Parse(await client.GetStringAsync("/gateway/admin/data"))!;

        Assert.Empty(data["services"]!.AsArray());
        Assert.Null(Find(data, "routes", "dev-api")["service"]);
    }

    private static string Q(string value) => $"\"{value}\"";

    private static string Services(string path, string dev, string qa, string? metadata = null) => ServicesRaw(path, Q(dev), Q(qa), metadata);

    private static string ServicesWithTwoAddresses(string path, string dev, string qa1, string qa2, string? metadata = null) =>
        ServicesRaw(path, Q(dev), $"[{Q(qa1)}, {Q(qa2)}]", metadata);

    private static string ServicesRaw(string path, string devJson, string qaJson, string? metadata)
    {
        var last = metadata is null ? "" : $",\"Metadata\":{{{metadata}}}";
        return """{"Services":{"shop-api":{"Path":"PATH","Backends":{"dev":DEV,"qa":QA}LAST}}}"""
            .Replace("PATH", path).Replace("DEV", devJson).Replace("QA", qaJson).Replace("LAST", last);
    }

    private static string RouteFile(string environment, string cluster, string address) => """{"ReverseProxy":{"Routes":{"ENVIRONMENT-api":{"ClusterId":"CLUSTER","Match":{"Path":"/shop/api/{**catch-all}"},"Metadata":{"Environment":"ENVIRONMENT"}}},"Clusters":{"CLUSTER":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}}}"""
        .Replace("ENVIRONMENT", environment).Replace("CLUSTER", cluster).Replace("ADDRESS", address);

    private static string CatchAllRoute(string address) => """{"ReverseProxy":{"Routes":{"everything":{"ClusterId":"everything","Match":{"Path":"/{**catch-all}"}}},"Clusters":{"everything":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}}}"""
        .Replace("ADDRESS", address);

    private static string ServiceMetadataRoute(string address) => """{"ReverseProxy":{"Routes":{"dev-api":{"ClusterId":"dev-api","Match":{"Path":"/shop/api/{**catch-all}"},"Metadata":{"Environment":"dev","Service":"x"}}},"Clusters":{"dev-api":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}}}"""
        .Replace("ADDRESS", address);

    private static string ClientRouteFile(string clientHash) => """{"Clients":{"shop-client":{"Environment":"dev","Routes":["dev-shop-api"],"Keys":["CLIENTHASH"]}}}"""
        .Replace("CLIENTHASH", clientHash);

    private static string DataRoutes(string address, string clientHash) => """{"ReverseProxy":{"Routes":{"dev-mock":{"ClusterId":"dev-app","Match":{"Path":"/mock/{**catch-all}"},"Metadata":{"Environment":"dev","Mock":"sample"}},"dev-post":{"ClusterId":"dev-app","Match":{"Path":"/post/{**catch-all}","Methods":["POST"]},"Metadata":{"Environment":"dev"}},"dev-split":{"ClusterId":"dev-split-a","Match":{"Path":"/split/{**catch-all}"},"Metadata":{"Environment":"dev","SplitCluster":"dev-split-b","SplitPercent":"50"}}},"Clusters":{"dev-app":{"Destinations":{"d1":{"Address":"ADDRESS"}}},"dev-split-a":{"SessionAffinity":{"Enabled":true},"Destinations":{"d1":{"Address":"ADDRESS"}}},"dev-split-b":{"SessionAffinity":{"Enabled":true},"Destinations":{"d1":{"Address":"ADDRESS"}}}}},"Mocks":{"sample":{"Body":"mocked"}},"Redirects":{"old":{"Environment":"dev","Path":"/old/{**catch-all}","Target":"/new/{**catch-all}"}},"Clients":{"shop-client":{"Environment":"dev","Routes":["dev-shop-api"],"Keys":["CLIENTHASH"],"RequestsPerMinute":"60"}}}"""
        .Replace("ADDRESS", address).Replace("CLIENTHASH", clientHash);

    private static Dictionary<string, string?> Keys(params string[] hashes) => hashes.Select((hash, index) => (Key: $"Gateway:AdminKeys:{index}", Hash: hash)).ToDictionary(pair => pair.Key, pair => (string?)pair.Hash);

    private static Dictionary<string, byte[]> Files(string dev, string qa) => new() { ["routes.dev.json"] = Encoding.UTF8.GetBytes(dev), ["routes.qa.json"] = Encoding.UTF8.GetBytes(qa) };

    private static JsonNode Find(JsonNode root, string section, string id) => root[section]!.AsArray().Single(item => item!["id"]!.GetValue<string>() == id)!;

    private static void AssertRoute(JsonNode data, string id, string? service, string path, string? url, string apiKey)
    {
        var route = Find(data, "routes", id);
        Assert.Equal(service, route["service"]?.GetValue<string>());
        Assert.Equal(path, route["path"]!.GetValue<string>());
        Assert.Equal(url, route["url"]?.GetValue<string>());
        Assert.Equal(apiKey, route["apiKey"]!.GetValue<string>());
    }

    private static async Task AssertContentAsync(HttpClient client, string path, string type)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
    }

    private static async Task AssertStatusAsync(HttpClient client, string path, string? key, HttpStatusCode status)
    {
        using var response = key is null ? await client.GetAsync(path) : await GetAsync(client, path, key);
        Assert.Equal(status, response.StatusCode);
    }

    private static async Task AssertRefusedAsync(HttpClient client, string path, string? key, HttpStatusCode status, string text)
    {
        using var response = key is null ? await client.GetAsync(path) : await GetAsync(client, path, key);
        Assert.Equal(status, response.StatusCode);
        Assert.Contains(text, await response.Content.ReadAsStringAsync());
    }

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

    private sealed class Gateway(string folder, string environment = "Development", string? services = null, string dev = "{}", string qa = "{}", Dictionary<string, string?>? settings = null, string? routesFolder = null, string? copyFolder = null) : WebApplicationFactory<Program>
    {
        private HttpClient? _client;
        public HttpClient Client => _client ??= ClientFor("https://localhost");
        public CheckedConfigProvider Provider => Services.GetRequiredService<CheckedConfigProvider>();
        public HttpClient ClientFor(string baseAddress) => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress), AllowAutoRedirect = false });
        public void Reload() => ((IConfigurationRoot)Services.GetRequiredService<IConfiguration>()).Reload();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            File.WriteAllText(Path.Combine(folder, "routes.dev.json"), dev);
            File.WriteAllText(Path.Combine(folder, "routes.qa.json"), qa);
            if (services is not null) File.WriteAllText(Path.Combine(folder, ServiceList.FileName), services);
            builder.UseEnvironment(environment).UseContentRoot(folder).UseSetting(StoredRoutes.SecondsSetting, "1");
            if (routesFolder is not null) builder.UseSetting(StoredRoutes.FolderSetting, routesFolder);
            if (copyFolder is not null) builder.UseSetting(StoredRoutes.CopySetting, copyFolder);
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
