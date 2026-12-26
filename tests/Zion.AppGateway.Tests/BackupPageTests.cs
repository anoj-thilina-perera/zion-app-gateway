using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Zion.AppGateway.Tests;

public sealed class BackupPageTests
{
    private const string AdminHost = "admin.example.test";
    private const string AdminBase = "https://admin.example.test";
    private const string AppsBase = "https://apps.example.test";
    private const string RemovedPlace = "routes.dev.json: ReverseProxy:Routes:shop:Transforms:0:Set";
    private const string TransformRouteTemplate = """{"ReverseProxy":{"Routes":{"shop":{"ClusterId":"shop","Match":{"Path":"/shop/api/{**catch-all}"},"Transforms":[{"RequestHeader":"X-Api-Key","Set":"SETTING"}]}},"Clusters":{"shop":{"Destinations":{"d1":{"Address":"http://127.0.0.1:9/"}}}}}}""";

    [Fact]
    public async Task A_backup_download_is_the_published_files_with_their_comment_and_is_logged()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var services = Services(("shop-api", "/shop/api", "http://127.0.0.1:9/"));
        var dev = "// keep this comment\n{}";
        var store = new RouteStore(storage);
        var version = store.Add(Bytes(Files(dev, "{}", services)), "first");
        store.Use(version);
        using var gateway = Start(temp, storage, services: services, dev: dev, adminHost: null, key: key, keyName: "anna");
        using var client = gateway.ClientFor(AdminBase);

        using var response = await GetAsync(client, $"/gateway/admin/versions/{version}/backup", key);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("0001", json["version"]!.GetValue<string>());
        var createdAt = DateTimeOffset.Parse(json["createdAt"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        Assert.InRange(DateTimeOffset.UtcNow - createdAt, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        var published = store.Read(version);
        foreach (var name in RouteFiles.AllNames)
        {
            Assert.Equal(published[name], Encoding.UTF8.GetBytes(json["files"]![name]!.GetValue<string>()));
        }

        Assert.Contains("// keep this comment", json["files"]!["routes.dev.json"]!.GetValue<string>());
        using var dataResponse = await GetAsync(client, "/gateway/admin/data", key);
        var data = JsonNode.Parse(await dataResponse.Content.ReadAsStringAsync())!;
        Assert.False(data["editing"]!["isOn"]!.GetValue<bool>());
        Assert.Contains(
            "A backup of version 0001 was downloaded on the admin page by admin key anna",
            gateway.Logs.Select(entry => entry.Message));
    }

    [Fact]
    public async Task A_backup_leaves_out_values_that_may_be_secrets()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var store = new RouteStore(storage);
        var version = store.Add(Bytes(Files(TransformRoute("very-hush-value"), "{}")), "first");
        store.Use(version);
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);

        using var response = await GetAsync(client, "/gateway/admin/versions/0001/backup", key);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("very-hush-value", text, StringComparison.Ordinal);
        var json = JsonNode.Parse(text)!;
        Assert.Equal([RemovedPlace], json["removed"]!.AsArray().Select(place => place!.GetValue<string>()).ToArray());
        Assert.Contains(SecretValues.Placeholder, json["files"]!["routes.dev.json"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("0009")]
    [InlineData("1")]
    [InlineData("../0001")]
    [InlineData("current")]
    public async Task A_backup_of_a_missing_version_is_not_found(string version)
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files()), "first"));
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);

        using var response = await GetAsync(client, $"/gateway/admin/versions/{version}/backup", key);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_backup_needs_the_key_the_admin_host_and_the_routes_folder()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files()), "first"));
        using (var gateway = Start(temp, storage, key: key))
        {
            using var admin = gateway.ClientFor(AdminBase);
            using var apps = gateway.ClientFor(AppsBase);

            using var noKey = await GetAsync(admin, "/gateway/admin/versions/0001/backup");

            Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

            using var wrongKey = await GetAsync(admin, "/gateway/admin/versions/0001/backup", "wrong");

            Assert.Equal(HttpStatusCode.Unauthorized, wrongKey.StatusCode);

            using var otherHost = await GetAsync(apps, "/gateway/admin/versions/0001/backup", key);

            Assert.Equal(HttpStatusCode.NotFound, otherHost.StatusCode);

            using var post = await PostAsync(admin, "/gateway/admin/versions/0001/backup", "{}", key);

            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        }

        using (var gateway = Start(temp, routesFolder: null, key: key))
        {
            using var admin = gateway.ClientFor(AdminBase);
            using var noFolder = await GetAsync(admin, "/gateway/admin/versions/0001/backup", key);

            Assert.Equal(HttpStatusCode.NotFound, noFolder.StatusCode);
        }
    }

    [Fact]
    public async Task A_version_that_cannot_be_read_says_why()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files()), "first"));
        store.Add(Bytes(Files(dev: "{ half")), "broken by hand");
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);

        using var broken = await GetAsync(client, "/gateway/admin/versions/0002/backup", key);
        Directory.Move(storage, storage + "-away");
        using var gone = await GetAsync(client, "/gateway/admin/versions/0001/backup", key);
        using var goneFiles = await GetAsync(client, "/gateway/admin/versions/0001", key);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, broken.StatusCode);
        Assert.Contains("routes.dev.json isn't valid JSON", JsonNode.Parse(await broken.Content.ReadAsStringAsync())!["error"]!.GetValue<string>());
        Assert.Equal((HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable), (gone.StatusCode, goneFiles.StatusCode));
    }

    [Fact]
    public async Task A_backup_posted_to_the_page_is_given_back_and_changes_nothing()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var store = new RouteStore(storage);
        store.Add(Bytes(Files(TransformRoute("very-hush-value"), "{}")), "first");
        store.Use(store.Add(Bytes(Files("// second\n{}", "{}")), "second"));
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        var downloaded = await DownloadAsync(client, key, "0001");

        using var response = await PostAsync(client, "/gateway/admin/backup", downloaded, key);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(RemovedPlace, downloaded);
        Assert.Equal(downloaded, await response.Content.ReadAsStringAsync());
        Assert.Equal(2, store.Versions().Count);
        Assert.Equal("0002", store.Current());
        Assert.Empty(store.Audit.Read(null, 50).Entries);
    }

    [Fact]
    public async Task A_backup_that_is_damaged_is_refused_with_400()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        var damaged = """
            {"format":"zion-app-gateway-backup","formatVersion":2,"version":"0001","createdAt":"2026-12-26T14:00:00+00:00","removed":[],"files":{"routes.dev.json":"{}","routes.qa.json":"{}"}}
            """;
        var cases = new (string Body, string Error)[]
        {
            ("", "This file isn't a backup of the gateway."),
            ("[]", "This file isn't a backup of the gateway."),
            ("null", "This file isn't a backup of the gateway."),
            (damaged, "This backup has format version 2. This gateway reads only version 1."),
        };

        foreach (var (body, error) in cases)
        {
            using var response = await PostAsync(client, "/gateway/admin/backup", body, key);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(error, JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task A_backup_post_needs_the_key_and_editing_to_be_on()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using (var gateway = Start(temp, storage, key: key))
        {
            using var client = gateway.ClientFor(AdminBase);

            using var noKey = await PostAsync(client, "/gateway/admin/backup", "{}");

            Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

            using var wrongKey = await PostAsync(client, "/gateway/admin/backup", "{}", "wrong");

            Assert.Equal(HttpStatusCode.Unauthorized, wrongKey.StatusCode);
        }

        using (var gateway = Start(temp, storage, adminHost: null, key: key))
        {
            using var client = gateway.ClientFor(AdminBase);

            using var response = await PostAsync(client, "/gateway/admin/backup", "{}", key);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("Editing is off", JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task The_whole_way_from_a_publish_to_a_backup_and_back_to_a_publish()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var services = Services(("shop-api", "/shop/api", "http://127.0.0.1:9/"));
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        Assert.Equal("0001", await PublishOkAsync(client, key, null, "first", Files("// first\n{}", "{}", services)));

        var downloaded = await DownloadAsync(client, key, "0001");

        Assert.Equal("0002", await PublishOkAsync(client, key, "0001", "second", Files("// second\n{}", "{}", services)));
        using var checkedBackup = await PostAsync(client, "/gateway/admin/backup", downloaded, key);

        Assert.Equal(HttpStatusCode.OK, checkedBackup.StatusCode);
        var backup = JsonNode.Parse(await checkedBackup.Content.ReadAsStringAsync())!;
        var files = backup["files"]!.AsObject().ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<string>());
        Assert.Equal("0003", await PublishOkAsync(client, key, "0002", "restored", files));
        var store = new RouteStore(storage);
        foreach (var name in RouteFiles.AllNames)
        {
            Assert.Equal(store.Read("0001")[name], store.Read("0003")[name]);
        }
    }

    [Fact]
    public async Task Publishing_files_with_a_removed_value_is_refused()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);

        using var response = await PostAsync(
            client,
            "/gateway/admin/versions",
            Body(new { after = (string?)null, note = (string?)null, files = Files(TransformRoute(SecretValues.Placeholder), "{}") }),
            key);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problems = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["problems"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
        Assert.Contains(problems, problem => problem.Contains("ReverseProxy:Routes:shop:Transforms:0:Set", StringComparison.Ordinal) && problem.Contains("has no value", StringComparison.Ordinal));
        Assert.Empty(new RouteStore(storage).Versions());
        Assert.Null(new RouteStore(storage).Current());
    }

    [Fact]
    public async Task A_setting_with_the_real_value_lets_such_files_be_published()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using var gateway = Start(temp, storage, dev: TransformRoute("deployed"), key: key);
        gateway.AppSettings["ReverseProxy:Routes:shop:Transforms:0:Set"] = "real-value";
        using var client = gateway.ClientFor(AdminBase);

        Assert.Equal("0001", await PublishOkAsync(client, key, null, null, Files(TransformRoute(SecretValues.Placeholder), "{}")));
        Assert.Single(new RouteStore(storage).Versions());
    }

    [Fact]
    public async Task The_backup_command_writes_the_version_in_use_or_the_one_given()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var store = new RouteStore(storage);
        var files = RouteStore.ReadFiles(WriteCandidate(temp, "seed", RouteFile("dev"), RouteFile("qa")));
        store.Add(files, "first");
        store.Use(store.Add(files, "second"));
        var currentFile = Path.Combine(temp.Dir, "current.json");

        var current = await RunAsync(temp, storage, RouteCommands.Save, currentFile);

        Assert.Equal(0, current.ExitCode);
        Assert.Equal("0002", Backup.Read(File.ReadAllBytes(currentFile)).Version);
        var oldFile = Path.Combine(temp.Dir, "old.json");

        var old = await RunAsync(temp, storage, RouteCommands.Save, oldFile, "1");

        Assert.Equal(0, old.ExitCode);
        Assert.Equal("0001", Backup.Read(File.ReadAllBytes(oldFile)).Version);
        var missingFile = Path.Combine(temp.Dir, "missing.json");

        var missing = await RunAsync(temp, storage, RouteCommands.Save, missingFile, "0009");

        Assert.Equal(1, missing.ExitCode);
        Assert.False(File.Exists(missingFile));
    }

    [Fact]
    public async Task The_backup_command_refuses_an_existing_file_and_says_when_nothing_is_published()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var store = new RouteStore(storage);
        var files = RouteStore.ReadFiles(WriteCandidate(temp, "seed", RouteFile("dev"), RouteFile("qa")));
        store.Use(store.Add(files, "first"));
        var existing = Path.Combine(temp.Dir, "existing.json");
        File.WriteAllText(existing, "keep me");

        var refused = await RunAsync(temp, storage, RouteCommands.Save, existing);

        Assert.Equal(1, refused.ExitCode);
        Assert.Equal("keep me", File.ReadAllText(existing));
        var emptyStorage = Path.Combine(temp.Dir, "empty");
        Directory.CreateDirectory(emptyStorage);
        var newFile = Path.Combine(temp.Dir, "new.json");

        var empty = await RunAsync(temp, emptyStorage, RouteCommands.Save, newFile);

        Assert.Equal(1, empty.ExitCode);
        Assert.Contains("Nothing is published yet.", empty.Output);
        Assert.False(File.Exists(newFile));
    }

    [Fact]
    public async Task The_backup_command_lists_the_removed_places()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files(TransformRoute("very-hush-value"), "{}")), "first"));
        var file = Path.Combine(temp.Dir, "backup.json");

        var result = await RunAsync(temp, storage, RouteCommands.Save, file);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(RemovedPlace, result.Output);
        Assert.Equal([RemovedPlace], Backup.Read(File.ReadAllBytes(file)).Removed);
    }

    [Fact]
    public async Task The_publish_command_restores_a_backup_with_the_usual_note_or_a_given_one()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var store = new RouteStore(storage);
        var files = RouteStore.ReadFiles(WriteCandidate(temp, "seed", RouteFile("dev"), RouteFile("qa")));
        store.Use(store.Add(files, "first"));
        var backupFile = Path.Combine(temp.Dir, "backup.json");
        File.WriteAllBytes(backupFile, Backup.Of("0001", store.Read("0001"), DateTimeOffset.UtcNow).ToJson());

        var usual = await RunAsync(temp, storage, RouteCommands.Publish, backupFile);

        Assert.Equal(0, usual.ExitCode);
        Assert.Equal("From the backup of version 0001", store.Versions().Single(version => version.Name == "0002").Note);
        var given = await RunAsync(temp, storage, RouteCommands.Publish, backupFile, "with my note");

        Assert.Equal(0, given.ExitCode);
        Assert.Equal("with my note", store.Versions().Single(version => version.Name == "0003").Note);
    }

    [Fact]
    public async Task The_publish_command_refuses_a_damaged_backup_and_publishes_nothing()
    {
        using var temp = new TempFolder();
        var storage = Path.Combine(temp.Dir, "storage");
        var store = new RouteStore(storage);
        var files = RouteStore.ReadFiles(WriteCandidate(temp, "seed", RouteFile("dev"), RouteFile("qa")));
        store.Use(store.Add(files, "first"));
        var damagedFile = Path.Combine(temp.Dir, "damaged.json");
        File.WriteAllText(
            damagedFile,
            """{"format":"zion-app-gateway-backup","formatVersion":1,"version":"0001","removed":[],"files":{"routes.dev.json":"{}","routes.qa.json":"{}"}}""");

        var result = await RunAsync(temp, storage, RouteCommands.Publish, damagedFile);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("The backup is damaged: 'createdAt' is missing or wrong.", result.Output);
        Assert.Equal("0001", store.Current());
        Assert.Single(store.Versions());
    }

    private static string TransformRoute(string setting) => TransformRouteTemplate.Replace("SETTING", setting);

    private static string Storage(TempFolder temp)
    {
        var storage = Path.Combine(temp.Dir, "storage");
        Directory.CreateDirectory(storage);
        return storage;
    }

    private static Gateway Start(
        TempFolder temp,
        string? routesFolder = null,
        string environment = "Production",
        string? services = null,
        string dev = "{}",
        string qa = "{}",
        string? adminHost = AdminHost,
        string? key = null,
        string keyName = "0")
    {
        var settings = new Dictionary<string, string?> { ["Gateway:AllowedBackends:0"] = "127.0.0.1" };
        if (adminHost is not null)
        {
            settings["Gateway:AdminHost"] = adminHost;
        }

        if (key is not null)
        {
            settings[$"Gateway:AdminKeys:{keyName}"] = ApiKey.Hash(key);
        }

        return new Gateway(temp.Dir, environment, services, dev, qa, settings, routesFolder, routesFolder is null ? null : Path.Combine(temp.Dir, "copy"));
    }

    private static string Services(params (string Name, string Path, string Address)[] services) =>
        "{\"Services\":{" + string.Join(",", services.Select(service => $"\"{service.Name}\":{{\"Path\":\"{service.Path}\",\"Backends\":{{\"dev\":\"{service.Address}\",\"qa\":\"{service.Address}\"}}}}")) + "}}";

    private static string RouteFile(string environment) =>
        """{"ReverseProxy":{"Routes":{"ENV-api":{"ClusterId":"ENV","Match":{"Path":"/shop/api/{**catch-all}"},"Metadata":{"Environment":"ENV"}}},"Clusters":{"ENV":{"Destinations":{"d1":{"Address":"https://ENV.example.com/"}}}}}}""".Replace("ENV", environment);

    private static Dictionary<string, string> Files(string dev = "{}", string qa = "{}", string? services = null)
    {
        var files = new Dictionary<string, string> { ["routes.dev.json"] = dev, ["routes.qa.json"] = qa };
        if (services is not null)
        {
            files["services.json"] = services;
        }

        return files;
    }

    private static Dictionary<string, byte[]> Bytes(IReadOnlyDictionary<string, string> files) =>
        files.ToDictionary(pair => pair.Key, pair => Encoding.UTF8.GetBytes(pair.Value));

    private static string WriteCandidate(TempFolder temp, string name, string dev, string qa)
    {
        var folder = Path.Combine(temp.Dir, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, RouteFiles.Names[0]), dev);
        File.WriteAllText(Path.Combine(folder, RouteFiles.Names[1]), qa);
        return folder;
    }

    private static string Body(object value) => JsonSerializer.Serialize(value);

    private static async Task<string> DownloadAsync(HttpClient client, string key, string version)
    {
        using var response = await GetAsync(client, $"/gateway/admin/versions/{version}/backup", key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<string> PublishOkAsync(HttpClient client, string key, string? after, string? note, IReadOnlyDictionary<string, string> files)
    {
        using var response = await PostAsync(client, "/gateway/admin/versions", Body(new { after, note, files }), key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["version"]!.GetValue<string>();
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key);
        }

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key);
        }

        return await client.SendAsync(request);
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(TempFolder temp, string? routesFolder, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = WriteCandidate(temp, "deployed", RouteFile("dev"), RouteFile("qa")), RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(typeof(StoredRoutes).Assembly.Location);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        if (routesFolder is null)
        {
            start.Environment.Remove("Gateway__RoutesFolder");
        }
        else
        {
            start.Environment["Gateway__RoutesFolder"] = routesFolder;
        }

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
        public Dictionary<string, string?> AppSettings { get; } = [];

        public ConcurrentQueue<(LogLevel Level, string Message)> Logs { get; } = [];

        public HttpClient ClientFor(string baseAddress) => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress), AllowAutoRedirect = false });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            File.WriteAllText(Path.Combine(folder, "routes.dev.json"), dev);
            File.WriteAllText(Path.Combine(folder, "routes.qa.json"), qa);
            if (services is not null)
            {
                File.WriteAllText(Path.Combine(folder, ServiceList.FileName), services);
            }

            builder.UseEnvironment(environment).UseContentRoot(folder).UseSetting(StoredRoutes.SecondsSetting, "3600");
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(AppSettings));
            builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider(Logs)));
            if (routesFolder is not null)
            {
                builder.UseSetting(StoredRoutes.FolderSetting, routesFolder);
            }

            if (copyFolder is not null)
            {
                builder.UseSetting(StoredRoutes.CopySetting, copyFolder);
            }

            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value ?? "");
            }
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "zion-backup-" + Guid.NewGuid().ToString("N"));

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
}
