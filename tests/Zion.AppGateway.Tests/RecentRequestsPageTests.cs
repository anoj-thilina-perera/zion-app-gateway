using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace Zion.AppGateway.Tests;

public sealed class RecentRequestsPageTests(CacheBackend backend) : IClassFixture<CacheBackend>
{
    private const string DeadBackend = "http://127.0.0.1:1/";
    private const string AdminHost = "admin.example.test";

    [Fact]
    public async Task A_request_to_a_route_with_an_environment_shows_its_fields_and_the_newest_is_first()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        AddRoute(settings, "dev-orders-api", "/orders/api/{**catch-all}");
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");
        var before = DateTimeOffset.UtcNow;

        using var first = await client.GetAsync("/dev/orders/api/one");
        using var second = await client.GetAsync("/dev/orders/api/two");

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (first.StatusCode, second.StatusCode));

        var list = await RequestsAsync(client, key);
        var newest = list["requests"]![0]!;
        var older = list["requests"]![1]!;

        Assert.True(list["isOn"]!.GetValue<bool>());
        Assert.Equal(
            ("GET", "/dev/orders/api/two", 200, "dev-orders-api", "dev", "orders", backend.Address, (string?)null, (string?)null),
            (Text(newest, "method"), Text(newest, "path"), Number(newest, "status"), Text(newest, "route"), Text(newest, "environment"),
                Text(newest, "answeredBy"), Text(newest, "backend"), OptionalText(newest, "client"), OptionalText(newest, "error")));
        Assert.False(string.IsNullOrWhiteSpace(Text(newest, "reference")));
        Assert.Matches("^[0-9a-f]{32}$", Text(newest, "traceId"));
        Assert.True(newest["milliseconds"]!.GetValue<double>() >= 0);
        Assert.InRange(newest["at"]!.GetValue<DateTimeOffset>(), before.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal("/dev/orders/api/one", Text(older, "path"));
    }

    [Fact]
    public async Task Query_headers_body_and_client_address_are_not_kept_and_path_secrets_are_hidden()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        AddRoute(settings, "dev-orders-api", "/orders/api/{**catch-all}");
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/dev/orders/api/people/alice@example.test/11111111-2222-3333-4444-555555555555?token=query-secret");
        request.Headers.TryAddWithoutValidation("Cookie", "session=cookie-secret");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer authorization-secret");
        request.Headers.TryAddWithoutValidation("X-Api-Key", "apikey-secret");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.77");
        request.Content = new StringContent("body-secret", Encoding.UTF8, "text/plain");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var page = await GetAsync(client, "/gateway/admin/requests", key);
        var text = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        foreach (var secret in new[]
        {
            "query-secret", "cookie-secret", "authorization-secret", "apikey-secret", "body-secret",
            "203.0.113.77", "alice@example.test", "11111111-2222-3333-4444-555555555555",
        })
        {
            Assert.DoesNotContain(secret, text);
        }

        var shown = RequestFor(JsonNode.Parse(text)!, "/dev/orders/api/people/[hidden]/[hidden]");

        Assert.Equal(200, Number(shown, "status"));
    }

    [Fact]
    public async Task An_api_key_client_is_named_and_a_refused_key_is_the_gateway_without_client()
    {
        var adminKey = ApiKey.Create();
        var apiKey = ApiKey.Create();
        var settings = Settings(adminKey);
        AddRoute(settings, "dev-keyed-api", "/keyed/api/{**catch-all}");
        settings["ReverseProxy:Routes:dev-keyed-api:Metadata:RequireApiKey"] = "true";
        settings["Clients:mobile:Keys:0"] = ApiKey.Hash(apiKey);
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");

        using var allowed = await GetWithApiKeyAsync(client, "/dev/keyed/api/x", apiKey);
        using var refused = await GetWithApiKeyAsync(client, "/dev/keyed/api/x", "wrong-key");

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Unauthorized), (allowed.StatusCode, refused.StatusCode));

        var list = await RequestsAsync(client, adminKey);
        var refusedRequest = list["requests"]![0]!;
        var allowedRequest = list["requests"]![1]!;

        Assert.Equal((401, "gateway", (string?)null), (Number(refusedRequest, "status"), Text(refusedRequest, "answeredBy"), OptionalText(refusedRequest, "client")));
        Assert.Equal((200, "orders", "mobile"), (Number(allowedRequest, "status"), Text(allowedRequest, "answeredBy"), Text(allowedRequest, "client")));
    }

    [Fact]
    public async Task A_dead_backend_is_502_with_its_error_kind_and_the_reference_of_the_error_page()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        AddRoute(settings, "dev-dead-api", "/dead/api/{**catch-all}", cluster: "dead", clusterAddress: DeadBackend);
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");

        using var failed = await client.GetAsync("/dev/dead/api/x");

        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);

        var body = await failed.Content.ReadAsStringAsync();
        var reference = WebUtility.HtmlDecode(Regex.Match(body, "Reference: <code>(.+?)</code>").Groups[1].Value);

        Assert.False(string.IsNullOrEmpty(reference));

        var shown = RequestFor(await RequestsAsync(client, key), "/dev/dead/api/x");

        Assert.Equal((502, "Request", reference), (Number(shown, "status"), Text(shown, "error"), Text(shown, "reference")));
    }

    [Fact]
    public async Task Cache_mock_redirect_and_unknown_paths_are_shown_as_they_were_answered()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        AddRoute(settings, "dev-cached-api", "/cache/api/{**catch-all}");
        settings["ReverseProxy:Routes:dev-cached-api:Metadata:CacheSeconds"] = "60";
        AddRoute(settings, "dev-mocked-api", "/mock/api/{**catch-all}");
        settings["ReverseProxy:Routes:dev-mocked-api:Metadata:Mock"] = "sample";
        settings["Mocks:sample:Body"] = "mocked";
        settings["Redirects:old:Path"] = "/old/{**catch-all}";
        settings["Redirects:old:Target"] = "/new/{**catch-all}";
        settings["Redirects:old:Environment"] = "dev";
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");

        using var first = await client.GetAsync("/dev/cache/api/x");
        using var copy = await client.GetAsync("/dev/cache/api/x");
        using var mock = await client.GetAsync("/dev/mock/api/x");
        using var redirect = await client.GetAsync("/dev/old/x");
        using var oddMethod = await client.SendAsync(new HttpRequestMessage(new HttpMethod(new string('X', 50)), "/dev/odd"));
        using var missing = await client.GetAsync("/dev/nowhere/x");

        Assert.Equal(
            (HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Found, HttpStatusCode.NotFound),
            (first.StatusCode, copy.StatusCode, mock.StatusCode, redirect.StatusCode, missing.StatusCode));

        var list = await RequestsAsync(client, key);
        var cacheRequests = list["requests"]!.AsArray().Where(request => Text(request!, "path") == "/dev/cache/api/x").ToArray();

        Assert.Equal(2, cacheRequests.Length);
        Assert.Equal(("cache", "orders"), (Text(cacheRequests[0]!, "answeredBy"), Text(cacheRequests[1]!, "answeredBy")));

        var mocked = RequestFor(list, "/dev/mock/api/x");

        Assert.Equal(("mock", "dev-mocked-api"), (Text(mocked, "answeredBy"), Text(mocked, "route")));

        var redirected = RequestFor(list, "/dev/old/x");

        Assert.Equal(("old", 302), (Text(redirected, "route"), Number(redirected, "status")));

        Assert.Equal(new string('X', 20), Text(RequestFor(list, "/dev/odd"), "method"));

        var unknown = RequestFor(list, "/dev/nowhere/x");

        Assert.Equal((404, (string?)null), (Number(unknown, "status"), OptionalText(unknown, "route")));
    }

    [Fact]
    public async Task A_backend_slower_than_the_cluster_timeout_is_504_with_request_timed_out()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        AddRoute(settings, "dev-slow-api", "/slow/api/{**catch-all}");
        settings["ReverseProxy:Clusters:orders:HttpRequest:ActivityTimeout"] = "00:00:00.1";
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");

        using var response = await client.GetAsync("/dev/slow/api/x?slow");

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);

        var shown = RequestFor(await RequestsAsync(client, key), "/dev/slow/api/x");

        Assert.Equal((504, "RequestTimedOut"), (Number(shown, "status"), Text(shown, "error")));
    }

    [Fact]
    public async Task A_caller_who_leaves_is_named_as_the_reason()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        AddRoute(settings, "dev-orders-api", "/orders/api/{**catch-all}");
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");
        using var leaving = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/dev/orders/api/x?slow", leaving.Token));

        // Nobody waits for the end of this request, so it can be recorded a little later.
        JsonArray shown;
        var waited = Stopwatch.StartNew();
        do
        {
            await Task.Delay(20);
            shown = (await RequestsAsync(client, key))["requests"]!.AsArray();
        }
        while (shown.Count == 0 && waited.Elapsed < TimeSpan.FromSeconds(10));

        Assert.Equal(("RequestCanceled", "orders"), (Text(Assert.Single(shown)!, "error"), Text(shown[0]!, "answeredBy")));
    }

    [Fact]
    public async Task A_caller_who_leaves_before_the_gateways_own_answer_gets_499()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        AddRoute(settings, "dev-mocked-api", "/mock/api/{**catch-all}");
        settings["ReverseProxy:Routes:dev-mocked-api:Metadata:Mock"] = "sample";
        settings["Mocks:sample:Body"] = "mocked";
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");

        await gateway.Server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("localhost");
            context.Request.Path = "/dev/mock/api/x";
            context.RequestAborted = new CancellationToken(canceled: true);
        });

        var shown = RequestFor(await RequestsAsync(client, key), "/dev/mock/api/x");

        Assert.Equal((499, "RequestCanceled"), (Number(shown, "status"), Text(shown, "error")));
    }

    [Fact]
    public async Task The_gateways_own_pages_are_never_in_the_list()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");

        using var health = await client.GetAsync("/healthz");
        using var status = await client.GetAsync("/gateway/status");
        using var admin = await client.GetAsync("/gateway/admin");
        using var data = await GetAsync(client, "/gateway/admin/data", key);
        using var requests = await GetAsync(client, "/gateway/admin/requests", key);

        Assert.All(
            new[] { health, status, admin, data, requests },
            response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        var list = await RequestsAsync(client, key);

        Assert.Empty(list["requests"]!.AsArray());
    }

    [Fact]
    public async Task The_setting_two_keeps_only_the_last_two_requests()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        settings["Gateway:RecentRequests"] = "2";
        AddRoute(settings, "dev-orders-api", "/orders/api/{**catch-all}");
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");

        foreach (var name in new[] { "a", "b", "c" })
        {
            using var response = await client.GetAsync($"/dev/orders/api/{name}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var list = await RequestsAsync(client, key);
        var paths = list["requests"]!.AsArray().Select(request => Text(request!, "path")).ToArray();

        Assert.Equal(2, Number(list, "keeps"));
        Assert.Equal(new[] { "/dev/orders/api/c", "/dev/orders/api/b" }, paths);
    }

    [Fact]
    public async Task The_setting_zero_turns_the_list_off()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        settings["Gateway:RecentRequests"] = "0";
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");

        using var response = await GetAsync(client, "/gateway/admin/requests", key);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"isOn\":false}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public void The_setting_not_a_number_stops_the_start()
    {
        var settings = Settings();
        settings["Gateway:RecentRequests"] = "many";
        using var gateway = Start(settings);

        var message = Assert.ThrowsAny<Exception>(() => gateway.ClientFor("https://localhost")).ToString();

        Assert.Contains("Use a whole number from 0 to 5000", message);
    }

    [Fact]
    public async Task Requests_and_clear_need_the_key_and_the_admin_host_and_clear_does_nothing_when_refused()
    {
        var key = ApiKey.Create();
        var settings = Settings(key, AdminHost);
        AddRoute(settings, "dev-orders-api", "/orders/api/{**catch-all}");
        using var gateway = Start(settings);
        using var admin = gateway.ClientFor("https://" + AdminHost);
        using var apps = gateway.ClientFor("https://apps.example.test");

        using var sent = await apps.GetAsync("/dev/orders/api/x");

        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);

        using var missingKeyGet = await GetAsync(admin, "/gateway/admin/requests");
        using var wrongKeyGet = await GetAsync(admin, "/gateway/admin/requests", "wrong-key");
        using var otherHostGet = await GetAsync(apps, "/gateway/admin/requests", key);
        using var missingKeyClear = await PostAsync(admin, "/gateway/admin/requests/clear");
        using var wrongKeyClear = await PostAsync(admin, "/gateway/admin/requests/clear", "wrong-key");
        using var otherHostClear = await PostAsync(apps, "/gateway/admin/requests/clear", key);

        // A browser asks the host name of the page for this by itself.
        using var icon = await admin.GetAsync("/favicon.ico");

        Assert.Equal(
            (HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.NotFound),
            (missingKeyGet.StatusCode, wrongKeyGet.StatusCode, otherHostGet.StatusCode, missingKeyClear.StatusCode, wrongKeyClear.StatusCode, otherHostClear.StatusCode));

        var list = await RequestsAsync(admin, key);

        RequestFor(list, "/dev/orders/api/x");
        Assert.Single(list["requests"]!.AsArray());
    }

    [Fact]
    public async Task Clear_with_the_key_empties_the_list_later_and_logs_who_did_it()
    {
        var key = ApiKey.Create();
        var settings = Settings(key, adminKeyName: "anna");
        AddRoute(settings, "dev-orders-api", "/orders/api/{**catch-all}");
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");
        using var sent = await client.GetAsync("/dev/orders/api/x");
        var before = await RequestsAsync(client, key);

        Assert.Single(before["requests"]!.AsArray());
        await Task.Delay(50);

        using var cleared = await PostAsync(client, "/gateway/admin/requests/clear", key);

        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);

        var list = await RequestsAsync(client, key);
        var messages = gateway.Logs.Select(entry => entry.Message).ToList();

        Assert.Empty(list["requests"]!.AsArray());
        Assert.True(list["since"]!.GetValue<DateTimeOffset>() > before["since"]!.GetValue<DateTimeOffset>());
        Assert.Contains("The list of recent requests was cleared on the admin page by admin key anna", messages);
    }

    [Fact]
    public async Task In_development_clear_without_a_key_needs_the_pages_own_origin()
    {
        var settings = Settings();
        AddRoute(settings, "dev-orders-api", "/orders/api/{**catch-all}");
        using var gateway = Start(settings, "Development");
        using var client = gateway.ClientFor("https://localhost");
        using var sent = await client.GetAsync("/dev/orders/api/x");

        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);

        using var forbidden = await PostAsync(client, "/gateway/admin/requests/clear", origin: "https://evil.example");
        var kept = await RequestsAsync(client);

        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Single(kept["requests"]!.AsArray());

        using var allowed = await PostAsync(client, "/gateway/admin/requests/clear", origin: "https://localhost");
        var cleared = await RequestsAsync(client);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Empty(cleared["requests"]!.AsArray());
    }

    [Fact]
    public async Task Get_on_requests_clear_is_not_found()
    {
        var key = ApiKey.Create();
        var settings = Settings(key);
        using var gateway = Start(settings);
        using var client = gateway.ClientFor("https://localhost");

        using var response = await GetAsync(client, "/gateway/admin/requests/clear", key);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static Gateway Start(Dictionary<string, string?> settings, string environment = "Test") => new(environment, settings);

    private static Dictionary<string, string?> Settings(string? adminKey = null, string? adminHost = null, string adminKeyName = "0")
    {
        var settings = new Dictionary<string, string?>();
        if (adminHost is not null)
        {
            settings["Gateway:AdminHost"] = adminHost;
        }

        if (adminKey is not null)
        {
            settings[$"Gateway:AdminKeys:{adminKeyName}"] = ApiKey.Hash(adminKey);
        }

        return settings;
    }

    private void AddRoute(
        Dictionary<string, string?> settings,
        string routeId,
        string path,
        string cluster = "orders",
        string? clusterAddress = null)
    {
        settings[$"ReverseProxy:Routes:{routeId}:ClusterId"] = cluster;
        settings[$"ReverseProxy:Routes:{routeId}:Match:Path"] = path;
        settings[$"ReverseProxy:Routes:{routeId}:Metadata:Environment"] = "dev";
        settings[$"ReverseProxy:Clusters:{cluster}:Destinations:d1:Address"] = clusterAddress ?? backend.Address;
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? adminKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (adminKey is not null)
        {
            request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, adminKey);
        }

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> GetWithApiKeyAsync(HttpClient client, string path, string apiKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Api-Key", apiKey);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string? adminKey = null, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        if (adminKey is not null)
        {
            request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, adminKey);
        }

        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        return await client.SendAsync(request);
    }

    private static async Task<JsonNode> RequestsAsync(HttpClient client, string? adminKey = null)
    {
        using var response = await GetAsync(client, "/gateway/admin/requests", adminKey);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private static JsonNode RequestFor(JsonNode list, string path) =>
        list["requests"]!.AsArray().Single(request => Text(request!, "path") == path)!;

    private static string Text(JsonNode node, string name) => node[name]!.GetValue<string>();

    private static string? OptionalText(JsonNode node, string name) => node[name]?.GetValue<string>();

    private static int Number(JsonNode node, string name) => node[name]!.GetValue<int>();

    private sealed class Gateway(string environment, Dictionary<string, string?> settings) : WebApplicationFactory<Program>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Logs { get; } = [];

        public HttpClient ClientFor(string baseAddress) =>
            CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress), AllowAutoRedirect = false });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider(Logs)));
            foreach (var pair in settings)
            {
                builder.UseSetting(pair.Key, pair.Value ?? "");
            }
        }
    }
}
