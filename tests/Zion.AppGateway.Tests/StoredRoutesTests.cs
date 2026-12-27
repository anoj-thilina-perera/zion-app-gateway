using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Zion.AppGateway.Tests;

public sealed class StoredRoutesTests
{
    [Fact]
    public async Task The_published_version_is_used_not_the_deployed_files()
    {
        using var temp = new TempFolder();
        await using var deployed = await FixedBackend.StartAsync("deployed");
        await using var one = await FixedBackend.StartAsync("one");
        WriteDeployed(temp.Dir, deployed.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        Published(storage, one.Address);
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"));
        var (client, provider) = Start(factory);

        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");
        await WaitForBodyAsync(client, "/qa/shop/api/x", "one");
        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Storage, Version: "0001" });
        Assert.Null(provider.State.Refused);
    }

    [Fact]
    public async Task Publishing_and_using_a_second_version_is_picked_up_and_going_back_works()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("one");
        await using var two = await FixedBackend.StartAsync("two");
        WriteDeployed(temp.Dir, two.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        var store = Published(storage, one.Address);
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"));
        var (client, provider) = Start(factory);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");

        store.Use(store.Add(Files(two.Address), null));
        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Storage, Version: "0002" });
        await WaitForBodyAsync(client, "/dev/shop/api/x", "two");
        await WaitForBodyAsync(client, "/qa/shop/api/x", "two");

        store.Use("0001");
        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Storage, Version: "0001" });
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");
        await WaitForBodyAsync(client, "/qa/shop/api/x", "one");
    }

    [Fact]
    public async Task Add_without_Use_changes_nothing()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("one");
        await using var two = await FixedBackend.StartAsync("two");
        WriteDeployed(temp.Dir, two.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        var store = Published(storage, one.Address);
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"));
        var (client, provider) = Start(factory);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");

        store.Add(Files(two.Address), null);
        await WaitForSecondsAsync(2.5);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");
        Assert.Equal("0001", provider.State.Routes?.Version);
        Assert.Null(provider.State.Refused);
    }

    [Fact]
    public async Task Both_files_of_a_version_are_taken_over_in_one_step()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("one");
        await using var two = await FixedBackend.StartAsync("two");
        WriteDeployed(temp.Dir, two.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        var store = Published(storage, one.Address);
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"), logs: logs);
        var (client, provider) = Start(factory);
        await WaitForBodyAsync(client, "/qa/shop/api/x", "one");
        var before = provider.State.InUseSince;

        store.Use(store.Add(Files(two.Address), null));
        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Storage, Version: "0002" } && provider.State.InUseSince > before);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "two");
        await WaitForBodyAsync(client, "/qa/shop/api/x", "two");
        var since = provider.State.InUseSince;
        await WaitForSecondsAsync(1.2);
        Assert.Equal(since, provider.State.InUseSince);
        Assert.Single(logs, l => l.Message.Contains("Version 0002 of the routes is in use", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_bad_version_is_refused_and_using_the_old_one_clears_it()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("one");
        WriteDeployed(temp.Dir, one.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        var store = Published(storage, one.Address);
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"));
        var (client, provider) = Start(factory);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");

        store.Use(store.Add(BadClusterFiles(one.Address), null));
        await WaitUntilAsync(() => provider.State.Refused is not null);
        Assert.Equal("0001", provider.State.Routes?.Version);
        Assert.Contains(provider.State.Refused!.Problems, p => p.Contains("missing-cluster", StringComparison.Ordinal));
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");

        store.Use("0001");
        await WaitUntilAsync(() => provider.State.Refused is null);
        Assert.Equal("0001", provider.State.Routes?.Version);
        await WaitForBodyAsync(client, "/qa/shop/api/x", "one");
    }

    [Fact]
    public async Task A_version_with_no_qa_routes_is_refused()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("one");
        WriteDeployed(temp.Dir, one.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        var store = Published(storage, one.Address);
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"));
        var (_, provider) = Start(factory);
        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Storage, Version: "0001" });

        store.Use(store.Add(NoQaRoutesFiles(one.Address), null));
        await WaitUntilAsync(() => provider.State.Refused is not null);
        Assert.Equal("0001", provider.State.Routes?.Version);
        Assert.Contains(provider.State.Refused!.Problems, p => p.Contains("environment 'qa'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Empty_storage_and_no_copy_uses_deployed_and_picks_up_the_first_version()
    {
        using var temp = new TempFolder();
        await using var deployed = await FixedBackend.StartAsync("deployed");
        await using var one = await FixedBackend.StartAsync("one");
        WriteDeployed(temp.Dir, deployed.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        Directory.CreateDirectory(storage);
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"));
        var (client, provider) = Start(factory);
        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Deployment });
        await WaitForBodyAsync(client, "/dev/shop/api/x", "deployed");

        Published(storage, one.Address);
        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Storage, Version: "0001" });
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");
        await WaitForBodyAsync(client, "/qa/shop/api/x", "one");
    }

    [Fact]
    public async Task The_copy_holds_the_same_bytes_as_the_used_version()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("one");
        var files = Files(one.Address);
        WriteDeployed(temp.Dir, one.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        var copy = Path.Combine(temp.Dir, "copy");
        var store = new RouteStore(storage);
        store.Use(store.Add(files, null));
        using var factory = new StoredGatewayFactory(temp.Dir, storage, copy);
        var (client, _) = Start(factory);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");

        await WaitUntilAsync(() => new RoutesCopy(copy).Read()?.Version == "0001");
        var stored = new RoutesCopy(copy).Read()!.Value.Files;
        Assert.Equal(files.Keys.Order(), stored.Keys.Order());
        foreach (var (name, content) in files)
        {
            Assert.True(content.AsSpan().SequenceEqual(stored[name]), name);
        }
    }

    [Fact]
    public async Task Deleted_storage_starts_from_the_copy_and_recovers_when_storage_returns()
    {
        using var temp = new TempFolder();
        await using var deployed = await FixedBackend.StartAsync("deployed");
        await using var one = await FixedBackend.StartAsync("one");
        await using var two = await FixedBackend.StartAsync("two");
        WriteDeployed(temp.Dir, deployed.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        var copy = Path.Combine(temp.Dir, "copy");
        SeedCopy(copy, one.Address);
        using var factory = new StoredGatewayFactory(temp.Dir, storage, copy);
        var (client, provider) = Start(factory);

        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Copy, Version: "0001" });
        Assert.Null(provider.State.Refused);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");
        Published(storage, two.Address);
        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Storage, Version: "0001" });
        await WaitForBodyAsync(client, "/dev/shop/api/x", "two");
        await WaitForBodyAsync(client, "/qa/shop/api/x", "two");
    }

    [Fact]
    public async Task Empty_storage_with_a_copy_uses_the_copy_not_the_deployed_files()
    {
        using var temp = new TempFolder();
        await using var deployed = await FixedBackend.StartAsync("deployed");
        await using var one = await FixedBackend.StartAsync("one");
        WriteDeployed(temp.Dir, deployed.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        Directory.CreateDirectory(storage);
        var copy = Path.Combine(temp.Dir, "copy");
        SeedCopy(copy, one.Address);
        using var factory = new StoredGatewayFactory(temp.Dir, storage, copy);
        var (client, provider) = Start(factory);

        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Copy, Version: "0001" });
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");
        await WaitForBodyAsync(client, "/qa/shop/api/x", "one");
    }

    [Fact]
    public async Task Broken_current_version_with_a_copy_starts_from_the_copy_with_a_refusal()
    {
        using var temp = new TempFolder();
        await using var deployed = await FixedBackend.StartAsync("deployed");
        await using var one = await FixedBackend.StartAsync("one");
        WriteDeployed(temp.Dir, deployed.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        var store = Published(storage, one.Address);
        store.Use(store.Add(BadClusterFiles(one.Address), null));
        var copy = Path.Combine(temp.Dir, "copy");
        SeedCopy(copy, one.Address);
        using var factory = new StoredGatewayFactory(temp.Dir, storage, copy);
        var (client, provider) = Start(factory);

        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Copy, Version: "0001" });
        Assert.NotNull(provider.State.Refused);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");
        Assert.NotNull(provider.State.Refused);

        store.Use("0001");
        await WaitUntilAsync(() => provider.State is { Refused: null, Routes: { From: RoutesFrom.Storage, Version: "0001" } });
    }

    [Fact]
    public void Broken_current_version_with_no_copy_stops_the_start()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var store = Published(storage, "http://invalid.test/");
        store.Use(store.Add(BadClusterFiles("http://invalid.test/"), null));
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"));

        var exception = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(exception);
        var message = exception!.ToString();
        Assert.Contains("can't start", message);
        Assert.Contains("missing-cluster", message);
    }

    [Fact]
    public void Missing_storage_with_no_copy_stops_the_start_naming_the_folder()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "missing-storage");
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"));

        var exception = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(exception);
        var message = exception!.ToString();
        Assert.Contains("can't start", message);
        Assert.Contains(storage, message);
    }

    [Fact]
    public async Task A_missing_folder_is_made_when_the_setting_says_so()
    {
        using var temp = new TempFolder();
        await using var backend = await FixedBackend.StartAsync("deployed");
        WriteDeployed(temp.Dir, backend.Address);
        var storage = Path.Combine(temp.Dir, "new", "storage");
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"), create: "true");

        var (client, provider) = Start(factory);

        Assert.True(Directory.Exists(storage));
        Assert.Equal(RoutesFrom.Deployment, provider.State.Routes!.From);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "deployed");
    }

    [Fact]
    public void A_folder_that_cannot_be_made_stops_the_start_naming_it()
    {
        using var temp = new TempFolder();
        var file = Path.Combine(temp.Dir, "file");
        File.WriteAllText(file, "");
        var storage = Path.Combine(file, "storage");
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"), create: "true");

        var message = Record.Exception(() => factory.CreateClient())?.ToString();

        Assert.Contains("can't start", message);
        Assert.Contains(storage, message);
    }

    [Fact]
    public async Task Storage_renamed_away_warns_once_and_is_read_again_when_it_returns()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("one");
        await using var two = await FixedBackend.StartAsync("two");
        WriteDeployed(temp.Dir, one.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        Published(storage, one.Address);
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var factory = new StoredGatewayFactory(temp.Dir, storage, Path.Combine(temp.Dir, "copy"), logs: logs);
        var (client, provider) = Start(factory);
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");

        var away = Path.Combine(temp.Dir, "away");
        Directory.Move(storage, away);
        await WaitUntilAsync(() => logs.Any(l => l.Level == LogLevel.Warning && l.Message.Contains("can't be read", StringComparison.Ordinal)));
        await WaitForSecondsAsync(3.3);
        Assert.Single(logs, l => l.Level == LogLevel.Warning && l.Message.Contains("can't be read", StringComparison.Ordinal));
        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");

        Published(away, two.Address);
        Directory.Move(away, storage);
        await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Storage, Version: "0002" });
        await WaitUntilAsync(() => logs.Any(l => l.Message.Contains("can be read again", StringComparison.Ordinal)));
        await WaitForBodyAsync(client, "/qa/shop/api/x", "two");
    }

    [Theory]
    [InlineData("Gateway:RoutesFolder", "relative/path")]
    [InlineData("Gateway:CreateRoutesFolder", "yes")]
    [InlineData("Gateway:RoutesCheckSeconds", "0")]
    [InlineData("Gateway:RoutesCheckSeconds", "abc")]
    [InlineData("Gateway:RoutesCheckSeconds", "3601")]
    public void Wrong_settings_stop_the_start_naming_the_setting(string setting, string value)
    {
        using var temp = new TempFolder();
        var folder = setting == StoredRoutes.FolderSetting ? value : Path.Combine(temp.Dir, "storage");
        var seconds = setting == StoredRoutes.SecondsSetting ? value : "1";
        using var factory = new StoredGatewayFactory(temp.Dir, folder, Path.Combine(temp.Dir, "copy"), seconds,
            create: setting == StoredRoutes.CreateSetting ? value : null);

        var exception = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(exception);
        var message = exception!.ToString();
        Assert.Contains(setting, message);
        Assert.Contains(value, message);
    }

    [Fact]
    public async Task Status_page_names_where_the_routes_came_from()
    {
        using var temp = new TempFolder();
        await using var deployed = await FixedBackend.StartAsync("deployed");
        await using var one = await FixedBackend.StartAsync("one");
        WriteDeployed(temp.Dir, deployed.Address);
        var storage = Path.Combine(temp.Dir, "storage");
        var copy = Path.Combine(temp.Dir, "copy");
        Published(storage, one.Address);

        using (var factory = new StoredGatewayFactory(temp.Dir, storage, copy))
        {
            var (client, provider) = Start(factory);
            await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Storage, Version: "0001" });
            await WaitUntilAsync(() => new RoutesCopy(copy).Read()?.Version == "0001");
            Assert.Contains("version 0001", await client.GetStringAsync("/gateway/status"));
        }

        Directory.Delete(storage, recursive: true);
        Directory.CreateDirectory(storage);
        using (var factory = new StoredGatewayFactory(temp.Dir, storage, copy))
        {
            var (client, provider) = Start(factory);
            await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Copy, Version: "0001" });
            Assert.Contains("own copy of version 0001", await client.GetStringAsync("/gateway/status"));
        }

        Directory.Delete(copy, recursive: true);
        using (var factory = new StoredGatewayFactory(temp.Dir, storage, copy))
        {
            var (client, provider) = Start(factory);
            await WaitUntilAsync(() => provider.State.Routes is { From: RoutesFrom.Deployment });
            Assert.Contains("deployed ones", await client.GetStringAsync("/gateway/status"));
        }

        using (var factory = new StoredGatewayFactory(temp.Dir))
        {
            var client = factory.CreateClient();
            Assert.DoesNotContain("Route files:", await client.GetStringAsync("/gateway/status"));
        }
    }

    [Fact]
    public async Task Copy_folder_below_a_file_still_starts_and_warns()
    {
        using var temp = new TempFolder();
        await using var one = await FixedBackend.StartAsync("one");
        WriteDeployed(temp.Dir, one.Address);
        File.WriteAllText(Path.Combine(temp.Dir, "blocker"), "not a folder");
        var storage = Path.Combine(temp.Dir, "storage");
        Published(storage, one.Address);
        var copy = Path.Combine(temp.Dir, "blocker", "copy");
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var factory = new StoredGatewayFactory(temp.Dir, storage, copy, logs: logs);
        var (client, provider) = Start(factory);

        await WaitForBodyAsync(client, "/dev/shop/api/x", "one");
        await WaitUntilAsync(() => logs.Any(l => l.Level == LogLevel.Warning && l.Message.Contains("can't keep its own copy", StringComparison.Ordinal)));
        Assert.Equal("0001", provider.State.Routes?.Version);
    }

    private static Dictionary<string, byte[]> Files(string address) => Pair(address);

    private static Dictionary<string, byte[]> BadClusterFiles(string address) => Pair(address, "missing-cluster");

    private static Dictionary<string, byte[]> NoQaRoutesFiles(string address) => Pair(address, emptyQa: true);

    private static Dictionary<string, byte[]> Pair(string address, string? devCluster = null, bool emptyQa = false) => new()
    {
        ["routes.dev.json"] = Utf8(RouteFile("dev", "dev-api", address, devCluster)),
        ["routes.qa.json"] = Utf8(emptyQa ? EmptyRoutesFile() : RouteFile("qa", "qa-api", address)),
    };

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static RouteStore Published(string folder, string address)
    {
        var store = new RouteStore(folder);
        store.Use(store.Add(Files(address), null));
        return store;
    }

    private static void SeedCopy(string copy, string address) => new RoutesCopy(copy).Write("0001", Files(address));

    private static (HttpClient Client, CheckedConfigProvider Provider) Start(StoredGatewayFactory factory)
    {
        var client = factory.CreateClient();
        return (client, factory.Services.GetRequiredService<CheckedConfigProvider>());
    }

    private static string RouteFile(string environment, string cluster, string address, string? clusterId = null)
    {
        var routeId = $"{environment}-api";
        clusterId ??= cluster;
        return $$"""
            {
              "ReverseProxy": {
                "Routes": {
                  "{{routeId}}": { "ClusterId": "{{clusterId}}", "Match": { "Path": "/shop/api/{**catch-all}" }, "Metadata": { "Environment": "{{environment}}" } }
                },
                "Clusters": {
                  "{{cluster}}": { "Destinations": { "d1": { "Address": "{{address}}" } } }
                }
              }
            }
            """;
    }

    private static string EmptyRoutesFile() => """{"ReverseProxy":{"Routes":{},"Clusters":{}}}""";

    private static void WriteDeployed(string folder, string address)
    {
        File.WriteAllText(Path.Combine(folder, "routes.dev.json"), RouteFile("dev", "dev-api", address));
        File.WriteAllText(Path.Combine(folder, "routes.qa.json"), RouteFile("qa", "qa-api", address));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("The expected state did not happen in 10 seconds.");
            }

            await Task.Delay(50);
        }
    }

    private static async Task WaitForSecondsAsync(double seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        await WaitUntilAsync(() => DateTime.UtcNow >= until);
    }

    private static async Task WaitForBodyAsync(HttpClient client, string path, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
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

    private sealed class StoredGatewayFactory(
        string contentRoot,
        string? routesFolder = null,
        string? copyFolder = null,
        string? checkSeconds = "1",
        ConcurrentQueue<(LogLevel Level, string Message)>? logs = null,
        string? create = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Test").UseContentRoot(contentRoot);
            if (routesFolder is not null) builder.UseSetting(StoredRoutes.FolderSetting, routesFolder);
            if (copyFolder is not null) builder.UseSetting(StoredRoutes.CopySetting, copyFolder);
            if (checkSeconds is not null) builder.UseSetting(StoredRoutes.SecondsSetting, checkSeconds);
            if (create is not null) builder.UseSetting(StoredRoutes.CreateSetting, create);
            if (logs is not null) builder.ConfigureLogging(l => l.AddProvider(new CollectingLoggerProvider(logs)));
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "zion-routes-" + Guid.NewGuid().ToString("N"));

        public TempFolder() => Directory.CreateDirectory(Dir);

        public void Dispose()
        {
            try
            {
                Directory.Delete(Dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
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
            ((IApplicationBuilder)app).Run(ctx => ctx.Response.WriteAsync(backend._body));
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
