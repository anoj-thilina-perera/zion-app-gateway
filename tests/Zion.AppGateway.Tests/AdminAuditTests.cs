using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Zion.AppGateway;

namespace Zion.AppGateway.Tests;

public sealed class AdminAuditTests
{
    private const string AdminHost = "admin.example.test";
    private const string AdminBase = "https://admin.example.test";
    private const string AppsBase = "https://apps.example.test";
    private const string UnknownClusterRoute = """{"ReverseProxy":{"Routes":{"broken":{"ClusterId":"missing","Match":{"Path":"/broken/{**catch-all}"}}}}}""";

    [Fact]
    public async Task A_publish_on_the_page_is_recorded_with_what_changed()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var deployed = Services(("same-api", "/same/api", "http://127.0.0.1:9/"), ("change-api", "/change/api", "http://127.0.0.1:9/"), ("gone-api", "/gone/api", "http://127.0.0.1:9/"));
        var published = Services(("same-api", "/same/api", "http://127.0.0.1:9/"), ("change-api", "/change/api", "http://127.0.0.1:9/v2/"), ("new-api", "/new/api", "http://127.0.0.1:9/"));
        using var gateway = Start(temp, storage, services: deployed, key: key);
        using var client = gateway.ClientFor(AdminBase);
        Assert.Equal("0001", await PublishOkAsync(client, key, null, "first line\nsecond line", Files("{}", "{}", published)));
        var entry = Assert.Single((await AuditAsync(client, key))["entries"]!.AsArray())!;
        Assert.Equal("published", entry["action"]!.GetValue<string>());
        Assert.Equal("0001", entry["version"]!.GetValue<string>());
        Assert.True(entry.AsObject().ContainsKey("before"));
        Assert.Null(entry["before"]);
        Assert.Equal("admin key 0", entry["who"]!.GetValue<string>());
        Assert.Equal("first line second line", entry["note"]!.GetValue<string>());
        var at = DateTimeOffset.Parse(entry["at"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        Assert.InRange(DateTimeOffset.UtcNow - at, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        var changes = entry["changes"]!.AsArray().Select(change => $"{change!["file"]}:{change["kind"]}:{change["name"]}:{change["what"]}").Order().ToArray();
        Assert.Equal(new[] { "services.json:service:change-api:changed", "services.json:service:gone-api:removed", "services.json:service:new-api:added" }, changes);
    }

    [Fact]
    public async Task A_named_admin_key_is_shown_with_its_name()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key, keyName: "anna");
        using var client = gateway.ClientFor(AdminBase);
        await PublishOkAsync(client, key, null, null, Files("{}", "{}"));
        var entry = Assert.Single((await AuditAsync(client, key))["entries"]!.AsArray())!;
        Assert.Equal("admin key anna", entry["who"]!.GetValue<string>());
    }

    [Fact]
    public async Task Publishing_twice_and_going_back_gives_three_entries_newest_first()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        Assert.Equal("0001", await PublishOkAsync(client, key, null, null, Files("{}", "{}")));
        Assert.Equal("0002", await PublishOkAsync(client, key, "0001", null, Files("// second\n{}", "{}")));
        Assert.Equal("0001", await PostVersionAsync(client, "/gateway/admin/use", Body(new { after = "0002", version = "0001" }), key));
        var entries = (await AuditAsync(client, key))["entries"]!.AsArray();
        Assert.Equal(3, entries.Count);
        AssertEntry(entries[0]!, "used", "0001", "0002");
        AssertEntry(entries[1]!, "published", "0002", "0001");
        AssertEntry(entries[2]!, "published", "0001", null);
        Assert.All(entries, entry => Assert.Equal("admin key 0", entry!["who"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Nothing_is_recorded_for_a_check_a_refusal_or_a_use_of_the_same_version()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        Assert.Equal("0001", await PublishOkAsync(client, key, null, null, Files("{}", "{}")));
        Assert.Equal(HttpStatusCode.OK, await PostStatusAsync(client, "/gateway/admin/check", Body(new { files = Files("{}", "{}") }), key));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await PostStatusAsync(client, "/gateway/admin/versions", Body(new { after = "0001", note = (string?)null, files = Files(UnknownClusterRoute, "{}") }), key));
        Assert.Equal(HttpStatusCode.Conflict, await PostStatusAsync(client, "/gateway/admin/versions", Body(new { after = (string?)null, note = (string?)null, files = Files("{}", "{}") }), key));
        Assert.Equal(HttpStatusCode.BadRequest, await PostStatusAsync(client, "/gateway/admin/versions", "", key));
        Assert.Equal("0001", await PostVersionAsync(client, "/gateway/admin/use", Body(new { after = "0001", version = "0001" }), key));
        Assert.Equal(HttpStatusCode.NotFound, await PostStatusAsync(client, "/gateway/admin/use", Body(new { after = "0001", version = "0009" }), key));
        var entry = Assert.Single((await AuditAsync(client, key))["entries"]!.AsArray())!;
        AssertEntry(entry, "published", "0001", null);
    }

    [Fact]
    public async Task The_audit_page_never_shows_values_from_the_files()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var address = "http://127.0.0.1:9/";
        var clientHash = ApiKey.Hash(ApiKey.Create());
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        await PublishOkAsync(client, key, null, null, Files(ClientAndRouteFile(address, clientHash), "{}"));
        var text = await AuditTextAsync(client, key);
        Assert.DoesNotContain(address, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(clientHash, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dev-api", text, StringComparison.Ordinal);
        Assert.Contains("shop-client", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_audit_page_needs_a_key_and_the_admin_host_and_has_no_post()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key);
        using var admin = gateway.ClientFor(AdminBase);
        using var apps = gateway.ClientFor(AppsBase);
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(admin, "/gateway/admin/audit", null));
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(admin, "/gateway/admin/audit", "wrong"));
        Assert.Equal(HttpStatusCode.NotFound, await GetStatusAsync(apps, "/gateway/admin/audit", key));
        Assert.Equal(HttpStatusCode.NotFound, await PostStatusAsync(admin, "/gateway/admin/audit", "{}", key));
    }

    [Fact]
    public async Task Without_a_storage_folder_the_audit_page_is_off()
    {
        using var temp = new TempFolder();
        var key = ApiKey.Create();
        using var gateway = Start(temp, routesFolder: null, key: key);
        using var client = gateway.ClientFor(AdminBase);
        using var response = await GetAsync(client, "/gateway/admin/audit", key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"isOn\":false}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_audit_page_shows_fifty_records_at_a_time_and_pages_with_before()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var store = new RouteStore(storage);
        for (var index = 0; index < 55; index++)
        {
            store.Audit.Add(AuditLog.Published, "0001", null, "tester", null, null);
        }
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        var first = await AuditAsync(client, key);
        Assert.Equal(50, first["entries"]!.AsArray().Count);
        Assert.True(first["hasMore"]!.GetValue<bool>());
        var second = await AuditAsync(client, key, first["entries"]!.AsArray()[^1]!["id"]!.GetValue<string>());
        Assert.Equal(5, second["entries"]!.AsArray().Count);
        Assert.False(second["hasMore"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(client, "/gateway/admin/audit?before=../../x", key));
    }

    [Fact]
    public async Task When_the_storage_folder_is_gone_publishing_and_the_audit_page_answer_503()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        Directory.Delete(storage, recursive: true);
        await AssertUnavailableAsync(client, "/gateway/admin/versions", Body(new { after = (string?)null, note = (string?)null, files = Files("{}", "{}") }), key);
        await AssertUnavailableAsync(client, "/gateway/admin/audit", null, key);
    }

    [Fact]
    public async Task When_the_audit_folder_cannot_be_written_publishing_fails_and_nothing_changes()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        await using var oldBackend = await FixedBackend.StartAsync("old");
        await using var newBackend = await FixedBackend.StartAsync("new");
        var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files("{}", "{}", Services(("old-api", "/old/api", oldBackend.Address)))), "old"));
        File.WriteAllText(Path.Combine(storage, "audit"), "not a folder");
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        using var apps = gateway.ClientFor(AppsBase);
        await WaitForRouteAsync(apps, "/dev/old/api/x", "old");
        var files = Files("{}", "{}", Services(("new-api", "/new/api", newBackend.Address)));
        await AssertUnavailableAsync(client, "/gateway/admin/versions", Body(new { after = "0001", note = (string?)null, files }), key);
        Assert.Equal("0001", store.Current());
        await AssertRouteAsync(apps, "/dev/old/api/x", "old");
    }

    [Fact]
    public async Task The_commands_write_records_and_create_a_new_storage_folder()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        Assert.False(Directory.Exists(storage));
        var first = await RunAsync(temp, storage, RouteCommands.Publish, WriteCandidate(temp, "one", RouteFile("dev"), RouteFile("qa")), "first note");
        Assert.Equal(0, first.ExitCode);
        var store = new RouteStore(storage);
        var entry = Assert.Single(store.Audit.Read(null, 50).Entries);
        Assert.Equal(AuditLog.Published, entry.Action);
        Assert.Equal("0001", entry.Version);
        Assert.Null(entry.Before);
        Assert.StartsWith("command line, ", entry.Who, StringComparison.Ordinal);
        var second = await RunAsync(temp, storage, RouteCommands.Publish, WriteCandidate(temp, "two", RouteFile("dev"), RouteFile("qa")));
        Assert.Equal(0, second.ExitCode);
        var used = await RunAsync(temp, storage, RouteCommands.Use, "1");
        Assert.Equal(0, used.ExitCode);
        var entries = store.Audit.Read(null, 50).Entries;
        Assert.Equal(3, entries.Count);
        Assert.Equal(AuditLog.Used, entries[0].Action);
        Assert.Equal("0001", entries[0].Version);
        Assert.Equal("0002", entries[0].Before);
        Assert.StartsWith("command line, ", entries[0].Who, StringComparison.Ordinal);
        Assert.Equal(AuditLog.Published, entries[1].Action);
        Assert.Equal("0002", entries[1].Version);
        Assert.Equal("0001", entries[1].Before);
    }

    [Fact]
    public async Task Use_repairs_a_broken_current_file_and_records_no_version_before()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var store = new RouteStore(storage);
        var files = RouteStore.ReadFiles(WriteCandidate(temp, "seed", RouteFile("dev"), RouteFile("qa")));
        store.Add(files, "first");
        store.Add(files, "second");
        File.WriteAllText(Path.Combine(storage, "current"), "broken");
        var result = await RunAsync(temp, storage, RouteCommands.Use, "1");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0001", store.Current());
        var entry = Assert.Single(store.Audit.Read(null, 50).Entries);
        Assert.Equal(AuditLog.Used, entry.Action);
        Assert.Equal("0001", entry.Version);
        Assert.Null(entry.Before);
        Assert.Null(entry.Changes);
    }

    [Fact]
    public async Task A_switch_that_fails_leaves_no_record()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var store = new RouteStore(storage);
        store.Add(RouteStore.ReadFiles(WriteCandidate(temp, "seed", RouteFile("dev"), RouteFile("qa"))), "first");
        Directory.CreateDirectory(Path.Combine(storage, "current", "in-the-way"));

        var result = await RunAsync(temp, storage, RouteCommands.Use, "1");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(store.Audit.Read(null, 50).Entries);
    }

    [Fact]
    public async Task Publishing_after_the_version_before_was_deleted_has_no_changes()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var store = new RouteStore(storage);
        var files = RouteStore.ReadFiles(WriteCandidate(temp, "seed", RouteFile("dev"), RouteFile("qa")));
        store.Add(files, "first");
        store.Add(files, "second");
        store.Use("0001");
        Directory.Delete(Path.Combine(storage, "versions", "0001"), recursive: true);
        var result = await RunAsync(temp, storage, RouteCommands.Publish, WriteCandidate(temp, "next", RouteFile("dev"), RouteFile("qa")), "next");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0003", store.Current());
        var entry = Assert.Single(store.Audit.Read(null, 50).Entries);
        Assert.Equal(AuditLog.Published, entry.Action);
        Assert.Equal("0003", entry.Version);
        Assert.Equal("0001", entry.Before);
        Assert.Null(entry.Changes);
    }

    [Fact]
    public async Task In_development_without_a_key_the_who_is_somebody_without_a_key()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        using var gateway = Start(temp, storage, environment: "Development", adminHost: null);
        using var client = gateway.ClientFor("https://localhost");
        Assert.Equal(HttpStatusCode.OK, await PostStatusAsync(client, "/gateway/admin/versions", Body(new { after = (string?)null, note = (string?)null, files = Files("{}", "{}") }), null));
        var entry = Assert.Single((await AuditAsync(client, null))["entries"]!.AsArray())!;
        Assert.Equal("somebody without a key", entry["who"]!.GetValue<string>());
    }

    private static string Storage(TempFolder temp)
    {
        var storage = Path.Combine(temp.Dir, "storage");
        Directory.CreateDirectory(storage);
        return storage;
    }

    private static Gateway Start(TempFolder temp, string? routesFolder = null, string environment = "Production", string? services = null, string dev = "{}", string qa = "{}", string? adminHost = AdminHost, string? key = null, string keyName = "0")
    {
        var settings = new Dictionary<string, string?> { ["Gateway:AllowedBackends:0"] = "127.0.0.1" };
        if (adminHost is not null) settings["Gateway:AdminHost"] = adminHost;
        if (key is not null) settings[$"Gateway:AdminKeys:{keyName}"] = ApiKey.Hash(key);
        return new Gateway(temp.Dir, environment, services, dev, qa, settings, routesFolder, routesFolder is null ? null : Path.Combine(temp.Dir, "copy"));
    }

    private static string Services(params (string Name, string Path, string Address)[] services) =>
        "{\"Services\":{" + string.Join(",", services.Select(service => $"\"{service.Name}\":{{\"Path\":\"{service.Path}\",\"Backends\":{{\"dev\":\"{service.Address}\",\"qa\":\"{service.Address}\"}}}}")) + "}}";

    private static string ClientAndRouteFile(string address, string clientHash) => """{"ReverseProxy":{"Routes":{"dev-api":{"ClusterId":"dev-api","Match":{"Path":"/shop/api/{**catch-all}"},"Metadata":{"Environment":"dev","RequireApiKey":"true"}}},"Clusters":{"dev-api":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}},"Clients":{"shop-client":{"Environment":"dev","Routes":["dev-api"],"Keys":["HASH"]}}}""".Replace("ADDRESS", address).Replace("HASH", clientHash);

    private static string RouteFile(string environment) =>
        """{"ReverseProxy":{"Routes":{"ENV-api":{"ClusterId":"ENV","Match":{"Path":"/shop/api/{**catch-all}"},"Metadata":{"Environment":"ENV"}}},"Clusters":{"ENV":{"Destinations":{"d1":{"Address":"https://ENV.example.com/"}}}}}}""".Replace("ENV", environment);

    private static Dictionary<string, string> Files(string dev = "{}", string qa = "{}", string? services = null)
    {
        var files = new Dictionary<string, string> { ["routes.dev.json"] = dev, ["routes.qa.json"] = qa };
        if (services is not null) files["services.json"] = services;
        return files;
    }

    private static Dictionary<string, byte[]> Bytes(IReadOnlyDictionary<string, string> files) => files.ToDictionary(pair => pair.Key, pair => Encoding.UTF8.GetBytes(pair.Value));

    private static string WriteCandidate(TempFolder temp, string name, string dev, string qa)
    {
        var folder = Path.Combine(temp.Dir, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, RouteFiles.Names[0]), dev);
        File.WriteAllText(Path.Combine(folder, RouteFiles.Names[1]), qa);
        return folder;
    }

    private static string Body(object value) => JsonSerializer.Serialize(value);

    private static void AssertEntry(JsonNode entry, string action, string version, string? before)
    {
        Assert.Equal(action, entry["action"]!.GetValue<string>());
        Assert.Equal(version, entry["version"]!.GetValue<string>());
        Assert.Equal(before, entry["before"]?.GetValue<string>());
    }

    private static async Task<JsonNode> AuditAsync(HttpClient client, string? key, string? before = null)
    {
        var path = before is null ? "/gateway/admin/audit" : $"/gateway/admin/audit?before={Uri.EscapeDataString(before)}";
        return JsonNode.Parse(await AuditTextAsync(client, key, path))!;
    }

    private static async Task<string> AuditTextAsync(HttpClient client, string? key, string path = "/gateway/admin/audit")
    {
        using var response = await GetAsync(client, path, key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<string> PublishOkAsync(HttpClient client, string key, string? after, string? note, IReadOnlyDictionary<string, string> files) =>
        await PostVersionAsync(client, "/gateway/admin/versions", Body(new { after, note, files }), key);

    private static async Task<string> PostVersionAsync(HttpClient client, string path, string body, string key)
    {
        using var response = await PostAsync(client, path, body, key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["version"]!.GetValue<string>();
    }

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string path, string? key)
    {
        using var response = await GetAsync(client, path, key);
        return response.StatusCode;
    }

    private static async Task<HttpStatusCode> PostStatusAsync(HttpClient client, string path, string body, string? key)
    {
        using var response = await PostAsync(client, path, body, key);
        return response.StatusCode;
    }

    private static async Task AssertUnavailableAsync(HttpClient client, string path, string? body, string? key)
    {
        using var response = body is null ? await GetAsync(client, path, key) : await PostAsync(client, path, body, key);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]?.GetValue<string>()));
    }

    private static async Task AssertRouteAsync(HttpClient client, string path, string body)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(body, await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (key is not null) request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (key is not null) request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key);
        return await client.SendAsync(request);
    }

    private static async Task WaitForRouteAsync(HttpClient client, string path, string expected)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(10); ; await Task.Delay(50))
        {
            using var response = await client.GetAsync(path);
            if (response.StatusCode == HttpStatusCode.OK && await response.Content.ReadAsStringAsync() == expected) return;
            if (DateTime.UtcNow >= deadline) throw new TimeoutException($"The route {path} did not answer '{expected}' in 10 seconds.");
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(TempFolder temp, string? routesFolder, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = WriteCandidate(temp, "deployed", RouteFile("dev"), RouteFile("qa")), RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(StoredRoutes).Assembly.Location);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (routesFolder is null) start.Environment.Remove("Gateway__RoutesFolder");
        else start.Environment["Gateway__RoutesFolder"] = routesFolder;
        start.Environment["Gateway__RoutesCopyFolder"] = Path.Combine(temp.Dir, "copy");
        start.Environment["DOTNET_ENVIRONMENT"] = "Development";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output + await errors);
    }

    private sealed class Gateway(string folder, string environment, string? services, string dev, string qa, Dictionary<string, string?> settings, string? routesFolder, string? copyFolder) : WebApplicationFactory<Program>
    {
        public HttpClient ClientFor(string baseAddress) => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress), AllowAutoRedirect = false });
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            File.WriteAllText(Path.Combine(folder, "routes.dev.json"), dev);
            File.WriteAllText(Path.Combine(folder, "routes.qa.json"), qa);
            if (services is not null) File.WriteAllText(Path.Combine(folder, ServiceList.FileName), services);
            builder.UseEnvironment(environment).UseContentRoot(folder).UseSetting(StoredRoutes.SecondsSetting, "3600");
            if (routesFolder is not null) builder.UseSetting(StoredRoutes.FolderSetting, routesFolder);
            if (copyFolder is not null) builder.UseSetting(StoredRoutes.CopySetting, copyFolder);
            foreach (var (key, value) in settings) builder.UseSetting(key, value ?? "");
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "zion-audit-" + Guid.NewGuid().ToString("N"));
        public TempFolder() => Directory.CreateDirectory(Dir);
        public void Dispose() { try { Directory.Delete(Dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    private sealed class FixedBackend : IAsyncDisposable
    {
        private readonly string _body;
        private WebApplication? _app;
        private FixedBackend(string body) => _body = body;
        public string Address { get; private set; } = "";
        public static async Task<FixedBackend> StartAsync(string body)
        {
            var backend = new FixedBackend(body);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            ((IApplicationBuilder)app).Run(context => context.Response.WriteAsync(backend._body));
            await app.StartAsync();
            backend._app = app;
            backend.Address = app.Urls.First() + "/";
            return backend;
        }
        public ValueTask DisposeAsync() => _app is null ? ValueTask.CompletedTask : _app.DisposeAsync();
    }
}
