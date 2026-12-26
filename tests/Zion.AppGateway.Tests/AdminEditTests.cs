using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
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

public sealed class AdminEditTests
{
    private const string AdminHost = "admin.example.test";
    private const string AdminBase = "https://admin.example.test";
    private const string AppsBase = "https://apps.example.test";
    private const string Error400 = "The request has the wrong form.";
    private const string Error422 = "Nothing was changed, because these routes can't be used.";
    private const string LocalOnly = "Without an admin key, editing works only on localhost.";
    private const string OffNoHost = "Editing is off. Set Gateway:AdminHost first, so that the page has a host name that no app shares.";
    private const string OffNoFolder = "Editing is off. Set Gateway:RoutesFolder to a folder for the published versions first.";
    private const string UnknownClusterRoute = """{"ReverseProxy":{"Routes":{"broken":{"ClusterId":"missing","Match":{"Path":"/broken/{**catch-all}"}}},"Clusters":{}}}""";

    [Fact]
    public async Task Editing_is_on_by_default_and_off_with_a_reason_when_a_setting_is_missing()
    {
        await EditingCaseAsync(AdminHost, true, null, true);
        await EditingCaseAsync(null, true, OffNoHost, false);
        await EditingCaseAsync(AdminHost, false, OffNoFolder, false);
    }

    [Theory]
    [InlineData("true", null, true, true)]
    [InlineData("True", null, true, true)]
    [InlineData("false", null, false, false)]
    [InlineData("", null, false, false)]
    [InlineData("true", AdminHost, true, false)]
    public async Task Editing_on_a_shared_host_has_to_be_allowed_and_shows_a_warning(string value, string? adminHost, bool isOn, bool warns)
    {
        using var temp = new TempFolder(); var storage = Storage(temp); var key = ApiKey.Create();
        using var gateway = Start(temp, storage, adminHost: adminHost, key: key, sharedHost: value); using var client = gateway.ClientFor(AdminBase);

        await AssertEditingAsync(client, key, isOn, isOn ? null : OffNoHost);
        using var data = await GetAsync(client, "/gateway/admin/data", key);
        var warning = JsonNode.Parse(await data.Content.ReadAsStringAsync())!["editing"]!["warning"]?.GetValue<string>();
        Assert.Equal(warns, warning?.Contains("shares its address with the apps") ?? false);

        using var withoutKey = await PostAsync(client, "/gateway/admin/versions", Body(new { after = (string?)null, note = (string?)null, files = Files() }), null);
        Assert.Equal(HttpStatusCode.Unauthorized, withoutKey.StatusCode);
        if (!isOn) await AssertEditingOffAsync(client, key, OffNoHost);
        Assert.Empty(new RouteStore(storage).Versions());
        if (isOn) Assert.Equal("0001", await PublishOkAsync(client, key, null, null, Files()));
    }

    [Fact]
    public async Task Editing_on_a_shared_host_still_needs_a_folder()
    {
        using var temp = new TempFolder(); var key = ApiKey.Create();
        using var gateway = Start(temp, adminHost: null, key: key, sharedHost: "true"); using var client = gateway.ClientFor(AdminBase);

        await AssertEditingAsync(client, key, false, OffNoFolder);
        await AssertEditingOffAsync(client, key, OffNoFolder);
        using var data = await GetAsync(client, "/gateway/admin/data", key);
        Assert.Null(JsonNode.Parse(await data.Content.ReadAsStringAsync())!["editing"]!["warning"]);
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("1")]
    public void A_wrong_value_for_the_shared_host_stops_the_start(string value)
    {
        using var temp = new TempFolder();

        var error = Assert.ThrowsAny<Exception>(() => { using var gateway = Start(temp, adminHost: null, sharedHost: value); gateway.ClientFor(AdminBase); }).ToString();

        Assert.Contains($"Gateway:EditOnSharedHost is '{value}'. Use 'true' or 'false'.", error);
    }

    [Fact]
    public async Task Who_may_see_the_editing_addresses_follows_the_rules_for_the_key()
    {
        using var temp = new TempFolder(); var storage = Storage(temp); var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key); using var admin = gateway.ClientFor(AdminBase); using var apps = gateway.ClientFor(AppsBase);
        foreach (var (path, body) in EditRequests(Files()))
        {
            using (var response = await EditAsync(admin, path, body)) Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            using (var response = await EditAsync(admin, path, body, "wrong")) Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            using (var response = await EditAsync(apps, path, body, key)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.Empty(new RouteStore(storage).Versions());
    }

    [Fact]
    public async Task The_files_are_the_deployed_ones_until_a_version_is_published()
    {
        var key = ApiKey.Create(); var services = "// é deployed\n" + Services("shop-api", "/shop/api", "http://127.0.0.1:9/"); var dev = "// dev é\n{}";
        using (var temp = new TempFolder())
        {
            var storage = Storage(temp);
            using var gateway = Start(temp, storage, services: services, dev: dev, key: key); using var client = gateway.ClientFor(AdminBase);
            var json = await GetFilesAsync(client, key);
            Assert.True(json.AsObject().ContainsKey("version")); Assert.Null(json["version"]);
            AssertFileTexts(json, dev, services);
        }
        using (var temp = new TempFolder())
        {
            var storage = Storage(temp); var store = new RouteStore(storage);
            var versionServices = "// é version\n" + Services("shop-api", "/shop/api", "http://127.0.0.1:9/");
            var version = store.Add(Bytes(Files("{}", "{}", versionServices)), "note"); store.Use(version);
            using var gateway = Start(temp, storage, key: key); using var client = gateway.ClientFor(AdminBase);
            var json = await GetFilesAsync(client, key);
            Assert.Equal(version, json["version"]!.GetValue<string>()); AssertFileTexts(json, "{}", versionServices);
        }
        using (var temp = new TempFolder())
        {
            var storage = Storage(temp); var store = new RouteStore(storage);
            var version = store.Add(Bytes(Files("{}", "{}")), "no services"); store.Use(version);
            using var gateway = Start(temp, storage, key: key); using var client = gateway.ClientFor(AdminBase);
            var json = await GetFilesAsync(client, key);
            Assert.Equal(version, json["version"]!.GetValue<string>()); Assert.Null(json["files"]!["services.json"]);
        }
    }

    [Fact]
    public async Task Check_lists_the_problems_and_changes_nothing()
    {
        using var temp = new TempFolder(); var storage = Storage(temp);
        await using var backend = await FixedBackend.StartAsync("ok"); var key = ApiKey.Create();
        using var gateway = Start(temp, storage, dev: KeepRoute(backend.Address), key: key); using var client = gateway.ClientFor(AdminBase);
        var before = await RoutesJsonAsync(client, key);
        Assert.Empty(await CheckAsync(client, key, Files(KeepRoute(backend.Address), "{}")));
        var unknown = await CheckAsync(client, key, Files(UnknownClusterRoute, "{}"));
        Assert.Contains(unknown, problem => problem.Contains("missing", StringComparison.Ordinal));
        var broken = await CheckAsync(client, key, Files("{ broken", "{}"));
        Assert.Contains(broken, problem => problem.Contains("routes.dev.json", StringComparison.Ordinal) && problem.Contains("JSON", StringComparison.OrdinalIgnoreCase));
        var noBackends = await CheckAsync(client, key, Files("{}", "{}", """{"Services":{"lonely":{"Path":"/lonely"}}}"""));
        Assert.Contains(noBackends, problem => problem.Contains("lonely", StringComparison.Ordinal) && problem.Contains("Backends", StringComparison.Ordinal));
        Assert.Empty(new RouteStore(storage).Versions()); Assert.Equal(before, await RoutesJsonAsync(client, key));
    }

    [Fact]
    public async Task Publishing_a_new_version_puts_it_in_use_at_once()
    {
        using var temp = new TempFolder(); var storage = Storage(temp);
        await using var backend = await FixedBackend.StartAsync("new"); var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key); using var admin = gateway.ClientFor(AdminBase); using var apps = gateway.ClientFor(AppsBase);
        var services = Services("new-api", "/new/api", backend.Address); var dev = "// é comment\n{}"; var files = Files(dev, "{}", services); var note = "first é note";
        Assert.Equal("0001", await PublishOkAsync(admin, key, null, note, files));
        await WaitForRouteAsync(apps, "/dev/new/api/x", "new");
        var store = new RouteStore(storage); var version = Assert.Single(store.Versions());
        Assert.Equal("0001", version.Name); Assert.Equal(note, version.Note);
        var bytes = store.Read("0001");
        Assert.Equal(Encoding.UTF8.GetBytes(services), bytes["services.json"]); Assert.Equal(Encoding.UTF8.GetBytes(dev), bytes["routes.dev.json"]); Assert.Equal(Encoding.UTF8.GetBytes("{}"), bytes["routes.qa.json"]);
        Assert.Equal("0002", await PublishOkAsync(admin, key, "0001", "second", files)); Assert.Equal(2, store.Versions().Count);
    }

    [Fact]
    public async Task Publishing_routes_with_problems_changes_nothing()
    {
        using var temp = new TempFolder(); var storage = Storage(temp);
        await using var backend = await FixedBackend.StartAsync("ok"); var key = ApiKey.Create();
        using var gateway = Start(temp, storage, services: Services("shop-api", "/shop/api", backend.Address), key: key);
        using var client = gateway.ClientFor(AdminBase); using var apps = gateway.ClientFor(AppsBase);
        await AssertRouteAsync(apps, "/dev/shop/api/x", "ok");
        var files = Files(UnknownClusterRoute, "{}");
        using (var response = await PostAsync(client, "/gateway/admin/versions", Body(new { after = (string?)null, note = "bad", files }), key))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!; Assert.Equal(Error422, json["error"]!.GetValue<string>()); Assert.NotEmpty(Problems(json));
        }
        Assert.Empty(new RouteStore(storage).Versions()); await AssertRouteAsync(apps, "/dev/shop/api/x", "ok");
    }

    [Fact]
    public async Task Publishing_or_using_with_an_old_after_answers_409()
    {
        var key = ApiKey.Create(); var newFiles = Files("{}", "{}", Services("new-api", "/new/api", "http://127.0.0.1:9/"));
        using (var temp = new TempFolder())
        {
            var storage = Storage(temp); var store = new RouteStore(storage);
            store.Use(store.Add(Bytes(Files("{}", "{}", Services("old-api", "/old/api", "http://127.0.0.1:9/"))), "old")); store.Use(store.Add(Bytes(newFiles), "new"));
            using var gateway = Start(temp, storage, key: key); using var client = gateway.ClientFor(AdminBase);
            const string expected = "Version 0002 was published in the meantime. Load it before you publish.";
            foreach (var (path, body) in new[]
            {
                ("/gateway/admin/versions", Body(new { after = "0001", note = (string?)null, files = newFiles })), ("/gateway/admin/versions", Body(new { after = (string?)null, note = (string?)null, files = newFiles })),
                ("/gateway/admin/use", Body(new { after = "0001", version = "0001" })), ("/gateway/admin/use", Body(new { after = (string?)null, version = "0001" })),
            })
            {
                using var response = await PostAsync(client, path, body, key); await AssertErrorAsync(response, HttpStatusCode.Conflict, expected);
            }
            Assert.Equal("0002", store.Current()); Assert.Equal(2, store.Versions().Count);
        }
        using (var temp = new TempFolder())
        {
            var storage = Storage(temp);
            using var gateway = Start(temp, storage, key: key); using var client = gateway.ClientFor(AdminBase);
            const string expected = "Nothing is published any more. Load the files again before you publish.";
            using (var response = await PostAsync(client, "/gateway/admin/versions", Body(new { after = "0007", note = (string?)null, files = newFiles }), key)) await AssertErrorAsync(response, HttpStatusCode.Conflict, expected);
            using (var response = await PostAsync(client, "/gateway/admin/use", Body(new { after = "0007", version = "0009" }), key)) await AssertErrorAsync(response, HttpStatusCode.Conflict, expected);
            Assert.Empty(new RouteStore(storage).Versions());
        }
    }

    [Fact]
    public async Task Two_people_cannot_publish_at_the_same_moment()
    {
        using var temp = new TempFolder(); var storage = Storage(temp); var key = ApiKey.Create(); var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files("{}", "{}", Services("old-api", "/old/api", "http://127.0.0.1:9/"))), "old"));
        using var gateway = Start(temp, storage, key: key); using var first = gateway.ClientFor(AdminBase); using var second = gateway.ClientFor(AdminBase);
        var files = Files("{}", "{}", Services("new-api", "/new/api", "http://127.0.0.1:9/")); var body = Body(new { after = "0001", note = "race", files });
        var responses = await Task.WhenAll(PostAsync(first, "/gateway/admin/versions", body, key), PostAsync(second, "/gateway/admin/versions", body, key));
        try
        {
            Assert.Equal("0002", await VersionAsync(Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK)));
            var conflict = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
            await AssertErrorAsync(conflict, HttpStatusCode.Conflict, "Version 0002 was published in the meantime. Load it before you publish.");
        }
        finally { foreach (var response in responses) response.Dispose(); }
        Assert.Equal("0002", store.Current()); Assert.Equal(2, store.Versions().Count);
    }

    [Fact]
    public async Task Using_an_older_version_goes_back_and_bad_versions_are_refused()
    {
        using var temp = new TempFolder(); var storage = Storage(temp);
        await using var oldBackend = await FixedBackend.StartAsync("old"); await using var newBackend = await FixedBackend.StartAsync("new"); var key = ApiKey.Create();
        var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files("{}", "{}", Services("old-api", "/old/api", oldBackend.Address))), "old"));
        store.Use(store.Add(Bytes(Files("{}", "{}", Services("new-api", "/new/api", newBackend.Address))), "new"));
        using var gateway = Start(temp, storage, key: key); using var admin = gateway.ClientFor(AdminBase); using var apps = gateway.ClientFor(AppsBase);
        using (var response = await PostAsync(admin, "/gateway/admin/use", Body(new { after = "0002", version = "0001" }), key)) Assert.Equal("0001", await VersionAsync(response));
        await WaitForRouteAsync(apps, "/dev/old/api/x", "old"); await WaitForVersionAsync(admin, key, "0001");
        using (var response = await PostAsync(admin, "/gateway/admin/use", Body(new { after = "0001", version = "0009" }), key)) await AssertErrorAsync(response, HttpStatusCode.NotFound, "This version doesn't exist.");
        foreach (var name in new[] { "../x", "1x", "" })
        {
            using var response = await PostAsync(admin, "/gateway/admin/use", Body(new { after = "0001", version = name }), key);
            Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest);
            Assert.False(string.IsNullOrWhiteSpace(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]?.GetValue<string>()));
        }
        var bad = store.Add(Bytes(Files(UnknownClusterRoute, "{}")), "bad");
        using (var response = await PostAsync(admin, "/gateway/admin/use", Body(new { after = "0001", version = bad }), key))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!; Assert.Equal(Error422, json["error"]!.GetValue<string>()); Assert.NotEmpty(Problems(json));
        }
        Assert.Equal("0001", store.Current()); await AssertRouteAsync(apps, "/dev/old/api/x", "old");
    }

    [Fact]
    public async Task Wrong_bodies_are_refused_with_400_and_nothing_is_written_outside_the_storage()
    {
        using var temp = new TempFolder(); var storage = Storage(temp); var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key); using var client = gateway.ClientFor(AdminBase);
        foreach (var body in new[] { "", "[]", "{}", """{"files":{"../evil.json":"{}","routes.dev.json":"{}","routes.qa.json":"{}"}}""", """{"files":{"version.json":"{}","routes.dev.json":"{}","routes.qa.json":"{}"}}""", """{"files":{"routes.dev.json":"{}"}}""", """{"files":{"routes.dev.json":1,"routes.qa.json":"{}"}}""" })
        {
            using var response = await PostAsync(client, "/gateway/admin/check", body, key); await AssertErrorAsync(response, HttpStatusCode.BadRequest, Error400);
        }
        foreach (var body in new[] { "", "{}" })
        {
            using (var response = await PostAsync(client, "/gateway/admin/versions", body, key)) await AssertErrorAsync(response, HttpStatusCode.BadRequest, Error400);
            using (var response = await PostAsync(client, "/gateway/admin/use", body, key)) await AssertErrorAsync(response, HttpStatusCode.BadRequest, Error400);
        }
        Assert.Empty(new RouteStore(storage).Versions());
        Assert.DoesNotContain(Directory.EnumerateFiles(temp.Dir, "*", SearchOption.AllDirectories), path => Path.GetFileName(path) is "evil.json" or "version.json");
    }

    [Fact]
    public async Task Development_without_a_key_edits_only_from_localhost_with_a_matching_origin()
    {
        using var temp = new TempFolder(); var storage = Storage(temp);
        using var gateway = Start(temp, storage, environment: "Development", adminHost: null); using var local = gateway.ClientFor("https://localhost"); using var apps = gateway.ClientFor(AppsBase);
        using (var response = await GetAsync(local, "/gateway/admin/files")) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await CheckAsync(local, null, Files()));
        using (var response = await GetAsync(apps, "/gateway/admin/files")) await AssertErrorAsync(response, HttpStatusCode.Forbidden, LocalOnly);
        using (var response = await PostAsync(apps, "/gateway/admin/check", Body(new { files = Files() }))) await AssertErrorAsync(response, HttpStatusCode.Forbidden, LocalOnly);
        using (var response = await GetAsync(local, "/gateway/admin/files", origin: "https://evil.example")) await AssertErrorAsync(response, HttpStatusCode.Forbidden, LocalOnly);
        using (var response = await GetAsync(local, "/gateway/admin/files", origin: "https://localhost:9999")) await AssertErrorAsync(response, HttpStatusCode.Forbidden, LocalOnly);
        using (var response = await GetAsync(local, "/gateway/admin/files", origin: "https://localhost")) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task With_a_key_in_Production_a_foreign_origin_header_changes_nothing()
    {
        using var temp = new TempFolder(); var storage = Storage(temp); var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key); using var client = gateway.ClientFor(AdminBase);
        var files = Files();
        Assert.Equal("0001", await PublishOkAsync(client, key, null, "origin", files, "https://evil.example"));
        using (var response = await GetAsync(client, "/gateway/admin/files", key, "https://evil.example")) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Other_methods_and_paths_under_admin_still_give_404()
    {
        using var temp = new TempFolder(); var storage = Storage(temp); var key = ApiKey.Create(); var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files("{}", "{}")), "one"));
        using var gateway = Start(temp, storage, key: key); using var client = gateway.ClientFor(AdminBase);
        using (var response = await GetAsync(client, "/gateway/admin/check", key)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using (var response = await GetAsync(client, "/gateway/admin/use", key)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using (var response = await SendAsync(client, HttpMethod.Put, "/gateway/admin/versions", key)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using (var response = await SendAsync(client, HttpMethod.Delete, "/gateway/admin/versions/0001", key)) Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("0001", store.Current()); Assert.Single(store.Versions()); Assert.Equal(Encoding.UTF8.GetBytes("{}"), store.Read("0001")["routes.dev.json"]);
    }

    [Fact]
    public async Task When_the_storage_folder_is_gone_the_editing_addresses_answer_503()
    {
        using var temp = new TempFolder(); var storage = Storage(temp); var key = ApiKey.Create(); var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files("{}", "{}")), "one"));
        using var gateway = Start(temp, storage, key: key); using var client = gateway.ClientFor(AdminBase);
        Directory.Delete(storage, recursive: true);
        using (var response = await GetAsync(client, "/gateway/admin/files", key)) await AssertServiceUnavailableAsync(response);
        using (var response = await PostAsync(client, "/gateway/admin/versions", Body(new { after = (string?)null, note = (string?)null, files = Files() }), key)) await AssertServiceUnavailableAsync(response);
        using (var response = await PostAsync(client, "/gateway/admin/use", Body(new { after = (string?)null, version = "0001" }), key)) await AssertServiceUnavailableAsync(response);
    }

    [Fact]
    public async Task A_check_counts_the_app_settings_and_is_no_change_of_the_configuration()
    {
        const string good = "http://127.0.0.1:9/";
        using var temp = new TempFolder();
        var key = ApiKey.Create();
        using var gateway = Start(temp, Storage(temp), services: Services("shop-api", "/shop/api", good), key: key);
        gateway.AppSettings["ReverseProxy:Clusters:dev-shop-api:Destinations:d1:Address"] = good;
        using var client = gateway.ClientFor(AdminBase);
        var changed = gateway.Services.GetRequiredService<IConfiguration>().GetReloadToken();

        // Both addresses are wrong in the file, but an app setting replaces the one for dev.
        var problems = await CheckAsync(client, key, Files("{}", "{}", Services("shop-api", "/shop/api", "wrong")));

        Assert.Contains("qa-shop-api", Assert.Single(problems));
        Assert.False(changed.HasChanged);
    }

    [Fact]
    public async Task Losing_an_environment_or_the_service_list_is_refused()
    {
        using var temp = new TempFolder();
        var key = ApiKey.Create();
        var onlyDev = """{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"http://127.0.0.1:9/"}}}}""";
        using var gateway = Start(temp, Storage(temp), services: Services("shop-api", "/shop/api", "http://127.0.0.1:9/"), key: key);
        using var client = gateway.ClientFor(AdminBase);

        Assert.Contains("All routes of environment 'qa' are gone", Assert.Single(await CheckAsync(client, key, Files("{}", "{}", onlyDev))));
        Assert.StartsWith("The new version has no services.json", Assert.Single(await CheckAsync(client, key, Files())));
    }

    [Fact]
    public async Task The_log_names_the_place_of_the_key_and_never_the_key()
    {
        using var temp = new TempFolder();
        var key = ApiKey.Create();
        using var gateway = Start(temp, Storage(temp), key: key);
        using var client = gateway.ClientFor(AdminBase);

        await PublishOkAsync(client, key, null, "first line\nsecond line", Files());
        await PublishOkAsync(client, key, "0001", " ", Files());
        using (var response = await PostAsync(client, "/gateway/admin/use", Body(new { after = "0002", version = "0001" }), key))
        {
            Assert.Equal("0001", await VersionAsync(response));
        }

        var messages = gateway.Logs.Select(entry => entry.Message).ToList();
        Assert.Contains("Version 0001 was published on the admin page by admin key 0", messages);
        Assert.Contains("Version 0001 was chosen on the admin page by admin key 0", messages);
        Assert.DoesNotContain(messages, message => message.Contains(key, StringComparison.Ordinal) || message.Contains(ApiKey.Hash(key), StringComparison.OrdinalIgnoreCase));
        Assert.Equal([null, "first line second line"], new RouteStore(Path.Combine(temp.Dir, "storage")).Versions().Select(version => version.Note));
    }

    [Fact]
    public async Task A_byte_order_mark_is_no_part_of_the_text()
    {
        using var temp = new TempFolder();
        var key = ApiKey.Create();
        using var gateway = Start(temp, Storage(temp), dev: "\uFEFF{}", key: key);
        using var client = gateway.ClientFor(AdminBase);

        AssertFileTexts(await GetFilesAsync(client, key), "{}");
    }

    [Theory]
    [InlineData("versions", """{"after":null,"files":{"routes.dev.json":"{}","routes.qa.json":"{}"}}""")]
    [InlineData("versions", """{"note":null,"files":{"routes.dev.json":"{}","routes.qa.json":"{}"}}""")]
    [InlineData("versions", """{"after":1,"note":null,"files":{"routes.dev.json":"{}","routes.qa.json":"{}"}}""")]
    [InlineData("versions", """{"after":null,"note":"\ud83d","files":{"routes.dev.json":"{}","routes.qa.json":"{}"}}""")]
    [InlineData("use", """{"version":"0001"}""")]
    [InlineData("use", """{"after":null}""")]
    [InlineData("use", """{"after":null,"version":null}""")]
    public async Task A_request_with_something_missing_or_broken_is_refused(string path, string body)
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);

        using var response = await PostAsync(client, $"/gateway/admin/{path}", body, key);

        await AssertErrorAsync(response, HttpStatusCode.BadRequest, Error400);
        Assert.Empty(new RouteStore(storage).Versions());
    }

    private static string Storage(TempFolder temp) { var storage = Path.Combine(temp.Dir, "storage"); Directory.CreateDirectory(storage); return storage; }

    private static Gateway Start(TempFolder temp, string? routesFolder = null, string environment = "Production", string? services = null, string dev = "{}", string qa = "{}", string? adminHost = AdminHost, string? key = null, string? sharedHost = null)
    {
        var settings = new Dictionary<string, string?> { ["Gateway:AllowedBackends:0"] = "127.0.0.1" };
        if (adminHost is not null) settings["Gateway:AdminHost"] = adminHost; if (key is not null) settings["Gateway:AdminKeys:0"] = ApiKey.Hash(key);
        if (sharedHost is not null) settings["Gateway:EditOnSharedHost"] = sharedHost;
        return new Gateway(temp.Dir, environment, services, dev, qa, settings, routesFolder, routesFolder is null ? null : Path.Combine(temp.Dir, "copy"));
    }

    private static string Services(string name, string path, string address) => """{"Services":{"NAME":{"Path":"PATH","Backends":{"dev":"ADDRESS","qa":"ADDRESS"}}}}""".Replace("NAME", name).Replace("PATH", path).Replace("ADDRESS", address);

    private static string KeepRoute(string address) => """{"ReverseProxy":{"Routes":{"keep":{"ClusterId":"c","Match":{"Path":"/shop/api/{**catch-all}"}}},"Clusters":{"c":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}}}""".Replace("ADDRESS", address);

    private static Dictionary<string, string> Files(string dev = "{}", string qa = "{}", string? services = null) { var files = new Dictionary<string, string> { ["routes.dev.json"] = dev, ["routes.qa.json"] = qa }; if (services is not null) files["services.json"] = services; return files; }

    private static Dictionary<string, byte[]> Bytes(IReadOnlyDictionary<string, string> files) => files.ToDictionary(pair => pair.Key, pair => Encoding.UTF8.GetBytes(pair.Value));

    private static string Body(object value) => JsonSerializer.Serialize(value);

    private static List<string> Problems(JsonNode json) => json["problems"]!.AsArray().Select(item => item!.GetValue<string>()).ToList();

    private static (string Path, string? Body)[] EditRequests(IReadOnlyDictionary<string, string> files) =>
    [
        ("/gateway/admin/files", null), ("/gateway/admin/check", Body(new { files })),
        ("/gateway/admin/versions", Body(new { after = (string?)null, note = (string?)null, files })), ("/gateway/admin/use", Body(new { after = (string?)null, version = "0001" })),
    ];

    private static async Task EditingCaseAsync(string? adminHost, bool withFolder, string? reason, bool isOn)
    {
        using var temp = new TempFolder(); var storage = withFolder ? Storage(temp) : null; var key = ApiKey.Create();
        using var gateway = Start(temp, storage, adminHost: adminHost, key: key); using var client = gateway.ClientFor(AdminBase);
        await AssertEditingAsync(client, key, isOn, reason);
        if (storage is not null) Assert.Empty(new RouteStore(storage).Versions());
        if (!isOn) await AssertEditingOffAsync(client, key, reason!);
    }

    private static async Task AssertEditingAsync(HttpClient client, string key, bool isOn, string? reason) { using var response = await GetAsync(client, "/gateway/admin/data", key); Assert.Equal(HttpStatusCode.OK, response.StatusCode); var editing = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["editing"]!; Assert.Equal(isOn, editing["isOn"]!.GetValue<bool>()); Assert.True(editing.AsObject().ContainsKey("reason")); Assert.Equal(reason, editing["reason"]?.GetValue<string>()); }

    private static async Task AssertEditingOffAsync(HttpClient client, string key, string reason)
    {
        foreach (var (path, body) in EditRequests(Files()))
        {
            using var response = await EditAsync(client, path, body, key); await AssertErrorAsync(response, HttpStatusCode.Forbidden, reason);
        }
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string text) { Assert.Equal(status, response.StatusCode); Assert.Equal(text, JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!.GetValue<string>()); }

    private static async Task AssertServiceUnavailableAsync(HttpResponseMessage response) { Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode); Assert.False(string.IsNullOrWhiteSpace(JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]?.GetValue<string>())); }

    private static async Task<List<string>> CheckAsync(HttpClient client, string? key, IReadOnlyDictionary<string, string> files) { using var response = await PostAsync(client, "/gateway/admin/check", Body(new { files }), key); Assert.Equal(HttpStatusCode.OK, response.StatusCode); return Problems(JsonNode.Parse(await response.Content.ReadAsStringAsync())!); }

    private static async Task<string> RoutesJsonAsync(HttpClient client, string key) { using var response = await GetAsync(client, "/gateway/admin/data", key); Assert.Equal(HttpStatusCode.OK, response.StatusCode); return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["routes"]!.ToJsonString(); }

    private static async Task<JsonNode> GetFilesAsync(HttpClient client, string key) { using var response = await GetAsync(client, "/gateway/admin/files", key); Assert.Equal(HttpStatusCode.OK, response.StatusCode); return JsonNode.Parse(await response.Content.ReadAsStringAsync())!; }

    private static void AssertFileTexts(JsonNode json, string dev, string? services = null)
    {
        Assert.Equal("{}", json["files"]!["routes.qa.json"]!.GetValue<string>()); Assert.Equal(dev, json["files"]!["routes.dev.json"]!.GetValue<string>());
        if (services is not null) Assert.Equal(services, json["files"]!["services.json"]!.GetValue<string>());
    }

    private static async Task<string> VersionAsync(HttpResponseMessage response) { Assert.Equal(HttpStatusCode.OK, response.StatusCode); return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["version"]!.GetValue<string>(); }

    private static async Task<string> PublishOkAsync(HttpClient client, string key, string? after, string? note, IReadOnlyDictionary<string, string> files, string? origin = null) { using var response = await PostAsync(client, "/gateway/admin/versions", Body(new { after, note, files }), key, origin); return await VersionAsync(response); }

    private static async Task AssertRouteAsync(HttpClient client, string path, string body) { using var response = await client.GetAsync(path); Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Equal(body, await response.Content.ReadAsStringAsync()); }

    private static async Task<HttpResponseMessage> EditAsync(HttpClient client, string path, string? body, string? key = null) => body is null ? await GetAsync(client, path, key) : await PostAsync(client, path, body, key);

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? key = null, string? origin = null) { using var request = new HttpRequestMessage(HttpMethod.Get, path); if (key is not null) request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key); if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin); return await client.SendAsync(request); }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string body, string? key = null, string? origin = null) { using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") }; if (key is not null) request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key); if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin); return await client.SendAsync(request); }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string key) { using var request = new HttpRequestMessage(method, path); request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key); return await client.SendAsync(request); }

    private static async Task WaitForRouteAsync(HttpClient client, string path, string expected)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(10); ; await Task.Delay(50))
        {
            using var response = await client.GetAsync(path);
            if (response.StatusCode == HttpStatusCode.OK && await response.Content.ReadAsStringAsync() == expected) return;
            if (DateTime.UtcNow >= deadline) throw new TimeoutException($"The route {path} did not answer '{expected}' in 10 seconds.");
        }
    }

    private static async Task WaitForVersionAsync(HttpClient client, string key, string expected)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(10); ; await Task.Delay(50))
        {
            using var response = await GetAsync(client, "/gateway/admin/data", key); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            if (JsonNode.Parse(await response.Content.ReadAsStringAsync())!["config"]!["version"]?.GetValue<string>() == expected) return;
            if (DateTime.UtcNow >= deadline) throw new TimeoutException($"The configuration version did not become {expected} in 10 seconds.");
        }
    }

    private sealed class Gateway(string folder, string environment = "Development", string? services = null, string dev = "{}", string qa = "{}", Dictionary<string, string?>? settings = null, string? routesFolder = null, string? copyFolder = null) : WebApplicationFactory<Program>
    {
        /// <summary>These override the route files, like the app settings on App Service.</summary>
        public Dictionary<string, string?> AppSettings { get; } = [];

        public ConcurrentQueue<(LogLevel Level, string Message)> Logs { get; } = [];

        public HttpClient ClientFor(string baseAddress) => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress), AllowAutoRedirect = false });
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            File.WriteAllText(Path.Combine(folder, "routes.dev.json"), dev); File.WriteAllText(Path.Combine(folder, "routes.qa.json"), qa);
            if (services is not null) File.WriteAllText(Path.Combine(folder, ServiceList.FileName), services);
            builder.UseEnvironment(environment).UseContentRoot(folder).UseSetting(StoredRoutes.SecondsSetting, "3600");
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(AppSettings));
            builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider(Logs)));
            if (routesFolder is not null) builder.UseSetting(StoredRoutes.FolderSetting, routesFolder); if (copyFolder is not null) builder.UseSetting(StoredRoutes.CopySetting, copyFolder);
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
        private FixedBackend(string body) => _body = body;
        public string Address { get; private set; } = "";
        public static async Task<FixedBackend> StartAsync(string body)
        {
            var backend = new FixedBackend(body); var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders(); var app = builder.Build();
            ((IApplicationBuilder)app).Run(ctx => ctx.Response.WriteAsync(backend._body));
            await app.StartAsync(); backend._app = app; backend.Address = app.Urls.First() + "/";
            return backend;
        }
        public ValueTask DisposeAsync() => _app is null ? ValueTask.CompletedTask : _app.DisposeAsync();
    }
}
