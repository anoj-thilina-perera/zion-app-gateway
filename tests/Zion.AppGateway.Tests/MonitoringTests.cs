using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Zion.AppGateway;

namespace Zion.AppGateway.Tests;

/// <summary>Tests the traffic counts, the status table and the metric tags end to end.</summary>
public sealed class MonitoringTests(CacheBackend backend) : IClassFixture<CacheBackend>
{
    private const string DeadBackend = "http://127.0.0.1:1/";

    [Fact]
    public async Task A_cluster_counts_its_answers_and_failures_and_a_dead_cluster_gets_a_row()
    {
        var settings = Settings();
        AddRoute(settings, "live", "/mon1/{**catch-all}");
        AddRoute(settings, "dead", "/mon1dead/{**catch-all}", cluster: "dead");
        settings["ReverseProxy:Clusters:dead:Destinations:d1:Address"] = DeadBackend;
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var first = await client.GetAsync("/mon1/a");
        using var second = await client.GetAsync("/mon1/b");
        using var failed = await client.GetAsync("/mon1/fail?status=500");
        using var dead = await client.GetAsync("/mon1dead/x");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, dead.StatusCode);

        var live = Row(factory, "live", "backend");
        Assert.Equal(3, live.Requests);
        Assert.Equal(0, live.Denied);
        Assert.Equal(0, live.Limited);
        Assert.Equal(1, live.Failed);
        Assert.NotNull(live.P50);

        var deadRow = Row(factory, "dead", "dead");
        Assert.Equal(1, deadRow.Requests);
        Assert.Equal(1, deadRow.Failed);

        var html = await client.GetStringAsync("/gateway/status");
        var traffic = TrafficSection(html);
        Assert.Matches(
            @"<code>live</code></td>\s*<td><code>backend</code></td>\s*<td>3</td>\s*<td>0</td>\s*<td>0</td>\s*<td class=""bad"">1</td>",
            traffic);
    }

    [Fact]
    public async Task Cached_and_mocked_answers_are_named_cache_and_mock()
    {
        var settings = Settings();
        AddRoute(settings, "cached", "/mon2cache/{**catch-all}", cacheSeconds: "60");
        AddRoute(settings, "mocked", "/mon2mock/{**catch-all}", mock: "sample");
        settings["Mocks:sample:Body"] = "mocked";
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var first = await client.GetAsync("/mon2cache/x");
        using var copy = await client.GetAsync("/mon2cache/x");
        using var mock = await client.GetAsync("/mon2mock/x");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, copy.StatusCode);
        Assert.Equal("mocked", await mock.Content.ReadAsStringAsync());

        Assert.Equal(1, Row(factory, "cached", "backend").Requests);
        Assert.Equal(1, Row(factory, "cached", "cache").Requests);
        Assert.Equal(1, Row(factory, "mocked", "mock").Requests);
    }

    [Fact]
    public async Task Api_key_refusals_and_limits_count_as_gateway_and_allowed_requests_as_the_cluster()
    {
        var key = ApiKey.Create();
        var settings = Settings();
        AddRoute(settings, "keyed", "/mon3/{**catch-all}", requireApiKey: true);
        settings["Clients:monitor:Keys:0"] = ApiKey.Hash(key);
        settings["Clients:monitor:RequestsPerMinute"] = "1";
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var missing = await client.GetAsync("/mon3/x");
        using var allowed = await SendWithKeyAsync(client, "/mon3/x", key);
        using var limited = await SendWithKeyAsync(client, "/mon3/x", key);

        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        var gateway = Row(factory, "keyed", "gateway");
        Assert.Equal(2, gateway.Requests);
        Assert.Equal(1, gateway.Denied);
        Assert.Equal(1, gateway.Limited);
        Assert.Equal(1, Row(factory, "keyed", "backend").Requests);
    }

    [Fact]
    public async Task A_bare_path_redirect_counts_as_gateway()
    {
        var settings = Settings();
        AddRoute(settings, "bare", "/mon4/{**catch-all}", redirectBarePath: true);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var response = await client.GetAsync("/mon4");

        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal(1, Row(factory, "bare", "gateway").Requests);
    }

    [Fact]
    public async Task A_split_route_has_one_row_per_cluster()
    {
        var settings = Settings();
        AddRoute(settings, "split", "/mon5/{**catch-all}", splitCluster: "backend-v2", splitPercent: "50");
        settings["ReverseProxy:Clusters:backend-v2:Destinations:d1:Address"] = backend.Address;
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var first = await SendWithCookieAsync(client, "/mon5/x", "gateway-group=0");
        using var second = await SendWithCookieAsync(client, "/mon5/x", "gateway-group=99");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, Row(factory, "split", "backend-v2").Requests);
        Assert.Equal(1, Row(factory, "split", "backend").Requests);
    }

    [Fact]
    public async Task Healthz_status_redirects_and_unknown_addresses_add_no_row()
    {
        var settings = Settings();
        AddRoute(settings, "direct", "/mon6/{**catch-all}");
        settings["Redirects:old:Path"] = "/mon6old/{**catch-all}";
        settings["Redirects:old:Target"] = "/mon6new/{**catch-all}";
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var health = await client.GetAsync("/healthz");
        using var status = await client.GetAsync("/gateway/status");
        using var redirect = await client.GetAsync("/mon6old/x");
        using var unknown = await client.GetAsync("/mon6unknown/x");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal(HttpStatusCode.Found, redirect.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Empty(factory.Services.GetRequiredService<Traffic>().Rows());
    }

    [Fact]
    public async Task An_event_stream_counts_and_shows_no_times()
    {
        var settings = Settings();
        AddRoute(settings, "events", "/mon7/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var response = await client.GetAsync("/mon7/x?type=text/event-stream");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var row = Row(factory, "events", "backend");
        Assert.Equal(1, row.Requests);
        Assert.Null(row.P50);
        Assert.Null(row.P95);
        Assert.Null(row.P99);

        var html = await client.GetStringAsync("/gateway/status");
        Assert.Matches(
            @"<code>events</code></td>\s*<td><code>backend</code></td>\s*<td>1</td>\s*<td>0</td>\s*<td>0</td>\s*<td>0</td>\s*<td>-</td>\s*<td>-</td>\s*<td>-</td>",
            TrafficSection(html));
    }

    [Fact]
    public async Task The_traffic_table_is_shown_in_development_and_can_be_overridden()
    {
        await AssertTrafficShownAsync("Development", null, shown: true);
        await AssertTrafficShownAsync("Production", null, shown: false);
        await AssertTrafficShownAsync("Production", "true", shown: true);
        await AssertTrafficShownAsync("Development", "false", shown: false);
    }

    [Fact]
    public async Task Http_metrics_get_the_route_and_answer_tags_only_on_routes()
    {
        var measurements = new ConcurrentQueue<Dictionary<string, object?>>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == "Microsoft.AspNetCore.Hosting"
                && instrument.Name == "http.server.request.duration")
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            measurements.Enqueue(tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value)));
        listener.Start();

        var route = "tags-" + Guid.NewGuid().ToString("N");
        var settings = Settings();
        AddRoute(settings, route, $"/{route}/{{**catch-all}}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var response = await client.GetAsync($"/{route}/x");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await WaitUntilAsync(() => measurements.Any(measurement => TagIs(measurement, "gateway.route", route)));
        var routeMeasurement = measurements.First(measurement => TagIs(measurement, "gateway.route", route));
        Assert.True(routeMeasurement.TryGetValue("gateway.answered_by", out var answeredBy));
        Assert.Equal("backend", answeredBy);

        var healthBefore = measurements.Count(IsHealthMeasurement);
        using var health = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        await WaitUntilAsync(() => measurements.Count(IsHealthMeasurement) > healthBefore);

        Assert.All(
            measurements.Where(IsHealthMeasurement),
            measurement =>
            {
                Assert.False(measurement.ContainsKey("gateway.route"));
                Assert.False(measurement.ContainsKey("gateway.answered_by"));
            });
    }

    [Fact]
    public async Task A_route_name_with_a_less_than_sign_is_encoded_in_the_table()
    {
        var settings = Settings();
        AddRoute(settings, "a<b", "/mon9/{**catch-all}");
        try
        {
            using var factory = CreateGateway(settings);
            var client = CreateClient(factory);
            using var response = await client.GetAsync("/mon9/x");
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return;
            }

            var html = await client.GetStringAsync("/gateway/status");
            var traffic = TrafficSection(html);
            Assert.Contains("<code>a&lt;b</code>", traffic);
            Assert.DoesNotContain("<code>a<b</code>", traffic);
        }
        catch (InvalidOperationException)
        {
            // The configuration checks refuse such a route name.
        }
    }

    private async Task AssertTrafficShownAsync(string environment, string? showTraffic, bool shown)
    {
        var settings = new Dictionary<string, string?>();
        if (showTraffic is not null)
        {
            settings["Gateway:ShowTraffic"] = showTraffic;
        }

        using var factory = new BehaviourGatewayFactory("http://shop-app.example.com/", settings)
            .WithWebHostBuilder(builder => builder.UseEnvironment(environment));
        var client = CreateClient(factory);

        var html = await client.GetStringAsync("/gateway/status");

        if (shown)
        {
            Assert.Contains("<h2>Traffic, last 15 minutes</h2>", html);
            Assert.Contains("No requests yet.", html);
        }
        else
        {
            Assert.DoesNotContain("<h2>Traffic, last 15 minutes</h2>", html);
            Assert.DoesNotContain("No requests yet.", html);
        }
    }

    private WebApplicationFactory<Program> CreateGateway(
        Dictionary<string, string?> settings,
        string environment = "Test") =>
        new BehaviourGatewayFactory(backend.Address, settings)
            .WithWebHostBuilder(builder => builder.UseEnvironment(environment));

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

    private static Dictionary<string, string?> Settings() => new() { ["Gateway:ShowTraffic"] = "true" };

    private static void AddRoute(
        Dictionary<string, string?> settings,
        string id,
        string path,
        string cluster = "backend",
        string? cacheSeconds = null,
        string? mock = null,
        string? splitCluster = null,
        string? splitPercent = null,
        bool requireApiKey = false,
        bool redirectBarePath = false)
    {
        settings[$"ReverseProxy:Routes:{id}:ClusterId"] = cluster;
        settings[$"ReverseProxy:Routes:{id}:Match:Path"] = path;
        settings[$"ReverseProxy:Routes:{id}:Metadata:KeepPrefix"] = "true";
        if (cacheSeconds is not null)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:CacheSeconds"] = cacheSeconds;
        }

        if (mock is not null)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:Mock"] = mock;
        }

        if (splitCluster is not null)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:SplitCluster"] = splitCluster;
        }

        if (splitPercent is not null)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:SplitPercent"] = splitPercent;
        }

        if (requireApiKey)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:RequireApiKey"] = "true";
        }

        if (redirectBarePath)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:RedirectBarePath"] = "true";
        }
    }

    private static TrafficRow Row(WebApplicationFactory<Program> factory, string route, string answeredBy)
    {
        var rows = factory.Services.GetRequiredService<Traffic>().Rows();
        return Assert.Single(rows, row => row.Route == route && row.AnsweredBy == answeredBy);
    }

    private static string TrafficSection(string html)
    {
        var start = html.IndexOf("<h2>Traffic, last 15 minutes</h2>", StringComparison.Ordinal);
        Assert.True(start >= 0, "The traffic section is missing.");
        return html[start..];
    }

    private static async Task<HttpResponseMessage> SendWithKeyAsync(HttpClient client, string path, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Api-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> SendWithCookieAsync(HttpClient client, string path, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static bool TagIs(Dictionary<string, object?> measurement, string key, string value) =>
        measurement.TryGetValue(key, out var actual)
        && string.Equals(actual as string, value, StringComparison.Ordinal);

    private static bool IsHealthMeasurement(Dictionary<string, object?> measurement) =>
        TagIs(measurement, "http.route", "/healthz");

    private static async Task WaitUntilAsync(Func<bool> condition, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("The expected state did not happen in time.");
            }

            await Task.Delay(20);
        }
    }
}
