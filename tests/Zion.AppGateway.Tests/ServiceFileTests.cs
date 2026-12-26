using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Zion.AppGateway.Tests;

public sealed class ServiceFileTests
{
    [Fact]
    public async Task Deployed_services_json_routes_to_dev_and_qa_without_the_prefix()
    {
        using var temp = new TempFolder();
        await using var dev = await FixedBackend.StartAsync("dev");
        await using var qa = await FixedBackend.StartAsync("qa");
        using var app = new Gateway(temp.Dir, Services("/shop/api", dev.Address, qa.Address));
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "dev");
        await WaitForBodyAsync(app.Client, "/qa/shop/api/x", "qa");
        Assert.Equal("/x", dev.Path);
        Assert.Equal("/x", qa.Path);
    }

    [Fact]
    public async Task A_service_with_two_addresses_sends_requests_to_both_backends()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("ok");
        await using var two = await FixedBackend.StartAsync("ok");
        using var app = new Gateway(temp.Dir, ServicesWithTwoAddresses("/shop/api", one.Address, one.Address, two.Address));
        for (var i = 0; i < 60 && (one.Count == 0 || two.Count == 0); i++)
        {
            await WaitForBodyAsync(app.Client, "/qa/shop/api/x", "ok");
        }
        Assert.True(one.Count > 0);
        Assert.True(two.Count > 0);
    }

    [Fact]
    public async Task A_service_and_a_route_from_routes_dev_work_side_by_side()
    {
        using var temp = new TempFolder();
        await using var serviceDev = await FixedBackend.StartAsync("service");
        await using var serviceQa = await FixedBackend.StartAsync("service");
        await using var local = await FixedBackend.StartAsync("local");
        using var app = new Gateway(temp.Dir, Services("/shop/api", serviceDev.Address, serviceQa.Address),
            dev: RouteFile("dev", "dev-api", local.Address, path: "/other/{**catch-all}"));
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "service");
        await WaitForBodyAsync(app.Client, "/dev/other/x", "local");
        await WaitForBodyAsync(app.Client, "/qa/shop/api/x", "service");
    }

    [Fact]
    public async Task A_service_name_that_is_also_a_route_in_routes_dev_stops_the_start()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        using var app = new Gateway(temp.Dir, Services("/shop/api", backend.Address, backend.Address),
            dev: RouteFile("dev", "dev-api", backend.Address, routeId: "dev-shop-api", path: "/other/{**catch-all}"));
        var exception = Record.Exception(() => app.Client);
        Assert.NotNull(exception);
        Assert.Contains("'dev-shop-api' is in services.json and in routes.dev.json", exception!.ToString());
    }

    [Fact]
    public async Task Metadata_RequireApiKey_gives_401_without_a_key()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        using var app = new Gateway(temp.Dir,
            Services("/shop/api", backend.Address, backend.Address, "\"RequireApiKey\": \"true\""));
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Client.GetAsync("/dev/shop/api/x")).StatusCode);
    }

    [Fact]
    public async Task A_misspelt_metadata_key_stops_the_start_and_names_it()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        using var app = new Gateway(temp.Dir,
            Services("/shop/api", backend.Address, backend.Address, "\"RequiresToken\": \"true\""));
        var exception = Record.Exception(() => app.Client);
        Assert.NotNull(exception);
        var message = exception!.ToString();
        Assert.Contains("dev-shop-api", message);
        Assert.Contains("RequiresToken", message);
    }

    [Fact]
    public async Task A_path_with_a_last_slash_stops_the_start()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("ok");
        using var app = new Gateway(temp.Dir, Services("/shop/api/", backend.Address, backend.Address));
        var exception = Record.Exception(() => app.Client);
        Assert.NotNull(exception);
        Assert.Contains("Service 'shop-api'", exception!.ToString());
    }

    [Fact]
    public void Invalid_json_in_services_json_stops_the_start()
    {
        using var temp = new TempFolder();
        using var app = new Gateway(temp.Dir, "{ broken");
        var exception = Record.Exception(() => app.Client);
        Assert.NotNull(exception);
        Assert.Contains("services.json is not valid JSON", exception!.ToString());
    }

    [Fact]
    public async Task While_running_a_changed_services_json_is_picked_up()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("one");
        await using var two = await FixedBackend.StartAsync("two");
        using var app = new Gateway(temp.Dir, Services("/shop/api", one.Address, one.Address));
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "one");
        WriteServices(temp.Dir, Services("/shop/api", two.Address, two.Address));
        app.Reload();
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "two");
        Assert.Null(app.Provider.State.Refused);
    }

    [Fact]
    public async Task While_running_a_broken_services_json_is_refused_and_the_old_answer_stays()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("one");
        using var app = new Gateway(temp.Dir, Services("/shop/api", backend.Address, backend.Address));
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "one");
        WriteServices(temp.Dir, Services("/shop/api/", backend.Address, backend.Address));
        app.Reload();
        await WaitUntilAsync(() => app.Provider.State.Refused is not null);
        Assert.Contains(app.Provider.State.Refused!.Problems, p => p.Contains("Service 'shop-api'", StringComparison.Ordinal));
        Assert.Contains(app.Provider.GetConfig().Routes, route => route.RouteId == "dev-shop-api");
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "one");
        Assert.NotNull(app.Provider.State.Refused);
    }

    [Fact]
    public async Task While_running_deleting_services_json_is_refused_and_the_old_answer_stays()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("one");
        // The route files still have routes for both environments, so no other check refuses this.
        using var app = new Gateway(temp.Dir, Services("/shop/api", backend.Address, backend.Address),
            dev: RouteFile("dev", "dev-other", backend.Address, path: "/other/{**catch-all}"),
            qa: RouteFile("qa", "qa-other", backend.Address, path: "/other/{**catch-all}"));
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "one");
        File.Delete(Path.Combine(temp.Dir, ServiceList.FileName));
        app.ReloadServicesOnly();
        await WaitUntilAsync(() => app.Provider.State.Refused is not null);
        Assert.Contains(app.Provider.State.Refused!.Problems, p => p.Contains("services.json is missing.", StringComparison.Ordinal));
        Assert.Contains(app.Provider.GetConfig().Routes, route => route.RouteId == "dev-shop-api");
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "one");
    }

    [Fact]
    public async Task Without_services_json_the_gateway_starts_as_before()
    {
        using var temp = new TempFolder();
        using var app = new Gateway(temp.Dir);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task Storage_with_services_is_used_copied_and_going_back_without_it_is_accepted()
    {
        using var temp = new TempFolder();
        await using var newer = await FixedBackend.StartAsync("newer");
        await using var older = await FixedBackend.StartAsync("older");
        var storage = Path.Combine(temp.Dir, "storage");
        var copy = Path.Combine(temp.Dir, "copy");
        var store = new RouteStore(storage);
        store.Add(Files(
            ("routes.dev.json", RouteFile("dev", "dev-api", older.Address)),
            ("routes.qa.json", RouteFile("qa", "qa-api", older.Address))), null);
        var newFiles = Files(
            (ServiceList.FileName, Services("/shop/api", newer.Address, newer.Address)),
            ("routes.dev.json", "{}"),
            ("routes.qa.json", "{}"));
        store.Add(newFiles, null);
        store.Use("0002");
        using var app = new Gateway(temp.Dir, routesFolder: storage, copyFolder: copy);
        await WaitUntilAsync(() => app.Provider.State.Routes is { From: RoutesFrom.Storage, Version: "0002" });
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "newer");
        await WaitForBodyAsync(app.Client, "/qa/shop/api/x", "newer");
        await WaitUntilAsync(() =>
        {
            if (new RoutesCopy(copy).Read() is not { } read || read.Version != "0002") return false;
            return read.Files.TryGetValue(ServiceList.FileName, out var bytes)
                && bytes.AsSpan().SequenceEqual(newFiles[ServiceList.FileName]);
        });
        Assert.Null(app.Provider.State.Refused);
        store.Use("0001");
        await WaitUntilAsync(() => app.Provider.State is { Refused: null, Routes: { From: RoutesFrom.Storage, Version: "0001" } });
        await WaitForBodyAsync(app.Client, "/dev/shop/api/x", "older");
        await WaitForBodyAsync(app.Client, "/qa/shop/api/x", "older");
    }

    [Fact]
    public async Task Publish_uses_services_json_requires_it_and_accepts_an_empty_list()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var first = Candidate(temp.Dir, "first", Services("/shop/api", "https://dev.example.com/", "https://qa.example.com/"));
        var one = await RunAsync(temp.Dir, storage, RouteCommands.Publish, first);
        Assert.Equal(0, one.ExitCode);
        Assert.True(File.ReadAllBytes(Path.Combine(first, ServiceList.FileName)).AsSpan()
            .SequenceEqual(File.ReadAllBytes(Path.Combine(storage, "versions", "0001", ServiceList.FileName))));
        var refused = await RunAsync(temp.Dir, storage, RouteCommands.Publish, Candidate(temp.Dir, "second", null));
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("has no services.json", refused.Output);
        Assert.Equal(new[] { "0001" }, new RouteStore(storage).Versions().Select(version => version.Name));
        var third = Candidate(temp.Dir, "third", "{\"Services\": {}}",
            RouteFile("dev", "dev-api", "https://dev.example.com/"),
            RouteFile("qa", "qa-api", "https://qa.example.com/"));
        var empty = await RunAsync(temp.Dir, storage, RouteCommands.Publish, third);
        Assert.Equal(0, empty.ExitCode);
        Assert.Contains("Version 0002 is published", empty.Output);
    }

    private static string Q(string value) => $"\"{value}\"";

    private static string Services(string path, string dev, string qa, string? metadata = null) =>
        ServicesRaw(path, Q(dev), Q(qa), metadata);

    private static string ServicesWithTwoAddresses(string path, string dev, string qa1, string qa2) =>
        ServicesRaw(path, Q(dev), $"[{Q(qa1)}, {Q(qa2)}]", null);

    private static string ServicesRaw(string path, string devJson, string qaJson, string? metadata)
    {
        var last = metadata is null ? "" : $", \"Metadata\": {{ {metadata} }}";
        return $$"""
            {
              "Services": {
                "shop-api": {
                  "Path": "{{path}}",
                  "Backends": { "dev": {{devJson}}, "qa": {{qaJson}} }{{last}}
                }
              }
            }
            """;
    }

    private static string RouteFile(
        string environment, string cluster, string address, string? routeId = null,
        string path = "/shop/api/{**catch-all}") => $$"""
        {
          "ReverseProxy": {
            "Routes": {
              "{{routeId ?? environment + "-api"}}": {
                "ClusterId": "{{cluster}}",
                "Match": { "Path": "{{path}}" },
                "Metadata": { "Environment": "{{environment}}" }
              }
            },
            "Clusters": {
              "{{cluster}}": { "Destinations": { "d1": { "Address": "{{address}}" } } }
            }
          }
        }
        """;

    private static Dictionary<string, byte[]> Files(params (string Name, string Content)[] entries) =>
        entries.ToDictionary(entry => entry.Name, entry => Encoding.UTF8.GetBytes(entry.Content));

    private static string Candidate(string temp, string name, string? services, string dev = "{}", string qa = "{}")
    {
        var folder = Path.Combine(temp, name);
        Directory.CreateDirectory(folder);
        if (services is not null) File.WriteAllText(Path.Combine(folder, ServiceList.FileName), services);
        WriteRoutes(folder, dev, qa);
        return folder;
    }

    private static void WriteRoutes(string folder, string dev = "{}", string qa = "{}")
    {
        File.WriteAllText(Path.Combine(folder, "routes.dev.json"), dev);
        File.WriteAllText(Path.Combine(folder, "routes.qa.json"), qa);
    }

    private static void WriteServices(string folder, string json) =>
        File.WriteAllText(Path.Combine(folder, ServiceList.FileName), json);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("The expected state did not happen in 10 seconds.");
            await Task.Delay(50);
        }
    }

    private static async Task WaitForBodyAsync(HttpClient client, string path, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        string? body = null;
        while (DateTime.UtcNow < deadline)
        {
            var response = await client.GetAsync(path);
            body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.OK && body == expected) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Expected '{expected}' from {path}, got '{body}'.");
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string temp, string? routesFolder, params string[] args)
    {
        var deployed = Path.Combine(temp, "deployed");
        Directory.CreateDirectory(deployed);
        WriteRoutes(deployed);
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = deployed,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(typeof(StoredRoutes).Assembly.Location);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (routesFolder is null) start.Environment.Remove("Gateway__RoutesFolder");
        else start.Environment["Gateway__RoutesFolder"] = routesFolder;
        start.Environment["Gateway__RoutesCopyFolder"] = Path.Combine(temp, "copy");
        start.Environment["DOTNET_ENVIRONMENT"] = "Development";
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{string.Join(' ', args)} did not finish within 60 seconds.");
        }
        return (process.ExitCode, await output + await errors);
    }

    private sealed class Gateway(
        string folder,
        string? services = null,
        string dev = "{}",
        string qa = "{}",
        string? routesFolder = null,
        string? copyFolder = null) : WebApplicationFactory<Program>
    {
        private HttpClient? _client;

        public HttpClient Client => _client ??= CreateClient();

        public CheckedConfigProvider Provider => Services.GetRequiredService<CheckedConfigProvider>();

        public void Reload() => ((IConfigurationRoot)Services.GetRequiredService<IConfiguration>()).Reload();

        /// <summary>As when only this file changes: the others keep their values.</summary>
        public void ReloadServicesOnly() => ((IConfigurationRoot)Services.GetRequiredService<IConfiguration>()).Providers
            .OfType<JsonConfigurationProvider>().Single(file => file.Source.Path == ServiceList.FileName).Load();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            WriteRoutes(folder, dev, qa);
            if (services is not null) WriteServices(folder, services);
            builder.UseEnvironment("Test").UseContentRoot(folder).UseSetting(StoredRoutes.SecondsSetting, "1");
            if (routesFolder is not null) builder.UseSetting(StoredRoutes.FolderSetting, routesFolder);
            if (copyFolder is not null) builder.UseSetting(StoredRoutes.CopySetting, copyFolder);
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "zion-services-" + Guid.NewGuid().ToString("N"));

        public TempFolder() => Directory.CreateDirectory(Dir);

        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed class FixedBackend : IAsyncDisposable
    {
        private readonly string _body;
        private WebApplication? _app;
        private int _count;
        private volatile string? _path;

        private FixedBackend(string body) => _body = body;

        public string Address { get; private set; } = "";

        public int Count => Volatile.Read(ref _count);

        public string? Path => _path;

        public static async Task<FixedBackend> StartAsync(string body)
        {
            var backend = new FixedBackend(body);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var app = builder.Build();
            ((IApplicationBuilder)app).Run(ctx =>
            {
                Interlocked.Increment(ref backend._count);
                backend._path = ctx.Request.Path.Value;
                return ctx.Response.WriteAsync(backend._body);
            });
            await app.StartAsync();
            backend._app = app;
            backend.Address = app.Urls.First() + "/";
            return backend;
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null) await _app.DisposeAsync();
        }
    }
}
