using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Zion.AppGateway.Tests;

/// <summary>A backend that reports the headers it got and counts the requests.</summary>
public sealed class HeaderBackend : IAsyncLifetime
{
    private WebApplication? _app;
    private int _count;

    public string Address { get; private set; } = "";

    public int Count => Volatile.Read(ref _count);

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        ((IApplicationBuilder)_app).Run(async context =>
        {
            Interlocked.Increment(ref _count);
            var client = context.Request.Headers["X-Gateway-Client"].ToString();
            var key = context.Request.Headers["X-Api-Key"].ToString();
            await context.Response.WriteAsync($"client={client};key={key};method={context.Request.Method}");
        });
        await _app.StartAsync();
        Address = _app.Urls.First() + "/";
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }
}

/// <summary>Tests API keys, client limits and the client headers end to end.</summary>
public sealed class ApiKeyTests(HeaderBackend backend) : IClassFixture<HeaderBackend>
{
    private const string DeadBackend = "http://127.0.0.1:1/";

    [Fact]
    public async Task Requests_without_a_valid_key_are_refused_and_never_reach_the_backend()
    {
        var key = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        AddClient(settings, "dev-mobile", [key]);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using var missing = await client.SendAsync(RequestWithKey("/keyed/api/x"));
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("ApiKey", missing.Headers.WwwAuthenticate.ToString());
        Assert.Equal("text/plain; charset=utf-8", missing.Content.Headers.ContentType?.ToString());
        Assert.Equal("no-store", missing.Headers.CacheControl?.ToString());
        Assert.Equal("This address needs an API key in the X-Api-Key header.", await missing.Content.ReadAsStringAsync());

        using var emptyRequest = new HttpRequestMessage(HttpMethod.Get, "/keyed/api/x");
        emptyRequest.Headers.TryAddWithoutValidation("X-Api-Key", "");
        using var empty = await client.SendAsync(emptyRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, empty.StatusCode);
        Assert.Equal("ApiKey", empty.Headers.WwwAuthenticate.ToString());

        using var twoRequest = new HttpRequestMessage(HttpMethod.Get, "/keyed/api/x");
        twoRequest.Headers.TryAddWithoutValidation("X-Api-Key", new[] { key, key });
        using var two = await client.SendAsync(twoRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, two.StatusCode);
        Assert.Equal("ApiKey", two.Headers.WwwAuthenticate.ToString());

        using var unknown = await client.SendAsync(RequestWithKey("/keyed/api/x", "zgw_unknown"));
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal("ApiKey", unknown.Headers.WwwAuthenticate.ToString());
        Assert.Equal("This API key is not valid.", await unknown.Content.ReadAsStringAsync());

        using var hashed = await client.SendAsync(RequestWithKey("/keyed/api/x", ApiKey.Hash(key)));
        Assert.Equal(HttpStatusCode.Unauthorized, hashed.StatusCode);

        using var inQuery = await client.SendAsync(RequestWithKey($"/keyed/api/x?X-Api-Key={key}"));
        Assert.Equal(HttpStatusCode.Unauthorized, inQuery.StatusCode);

        Assert.Equal(before, backend.Count);

        using var good = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.Equal("client=dev-mobile;key=;method=GET", await good.Content.ReadAsStringAsync());
        Assert.Equal(before + 1, backend.Count);
    }

    [Fact]
    public async Task Backend_gets_the_client_name_and_only_key_routes_lose_the_key()
    {
        var key = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        AddRoute(settings, "open", "/open/api/{**catch-all}", environment: null, requireApiKey: false);
        AddClient(settings, "dev-mobile", [key]);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using var keyedRequest = new HttpRequestMessage(HttpMethod.Get, "/keyed/api/x");
        keyedRequest.Headers.TryAddWithoutValidation("X-Api-Key", key);
        keyedRequest.Headers.TryAddWithoutValidation("X-Gateway-Client", "spoofed");
        using var keyed = await client.SendAsync(keyedRequest);
        Assert.Equal(HttpStatusCode.OK, keyed.StatusCode);
        Assert.Equal("client=dev-mobile;key=;method=GET", await keyed.Content.ReadAsStringAsync());

        using var openRequest = new HttpRequestMessage(HttpMethod.Get, "/open/api/x");
        openRequest.Headers.TryAddWithoutValidation("X-Api-Key", "backend-key");
        openRequest.Headers.TryAddWithoutValidation("X-Gateway-Client", "spoofed");
        using var open = await client.SendAsync(openRequest);
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        Assert.Equal("client=;key=backend-key;method=GET", await open.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Two_keys_work_and_share_a_count_until_one_is_removed()
    {
        var first = ApiKey.Create();
        var second = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        var provider = new MutableProvider();
        provider.Put("Clients:dev-mobile:Keys:0", ApiKey.Hash(first));
        provider.Put("Clients:dev-mobile:Keys:1", ApiKey.Hash(second));
        provider.Put("Clients:dev-mobile:RequestsPerMinute", "5");
        var clock = new Clock { Now = Utc(2026, 1, 1, 12, 0, 0) };
        using var factory = CreateGateway(settings, provider, clock);
        var client = CreateClient(factory);
        var state = factory.Services.GetRequiredService<CheckedConfigProvider>();
        var clients = factory.Services.GetRequiredService<ApiClients>();

        using var firstResponse = await client.SendAsync(RequestWithKey("/keyed/api/x", first));
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        using var secondResponse = await client.SendAsync(RequestWithKey("/keyed/api/x", second));
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal(new ApiUsage(2, 2), clients.UsageOf(clients.All.Single()));

        var before = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("Clients:dev-mobile:Keys:0", ApiKey.Hash(second));
        provider.Remove("Clients:dev-mobile:Keys:1");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > before);

        using var old = await client.SendAsync(RequestWithKey("/keyed/api/x", first));
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        using var kept = await client.SendAsync(RequestWithKey("/keyed/api/x", second));
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
    }

    [Fact]
    public async Task Clients_are_limited_to_their_environment_and_routes()
    {
        var devKey = ApiKey.Create();
        var allKey = ApiKey.Create();
        var routesKey = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "orders-dev", "/orders/api/{**catch-all}", environment: "dev");
        AddRoute(settings, "other-dev", "/other/api/{**catch-all}", environment: "dev");
        AddRoute(settings, "orders-qa", "/orders/api/{**catch-all}", environment: "qa");
        AddRoute(settings, "plain", "/plain/api/{**catch-all}", environment: null);
        AddClient(settings, "dev-client", [devKey], environment: "dev");
        AddClient(settings, "all-client", [allKey]);
        AddClient(settings, "routes-client", [routesKey], environment: "dev", routes: ["orders-dev"]);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(RequestWithKey("/dev/orders/api/x", devKey))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(RequestWithKey("/qa/orders/api/x", devKey))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(RequestWithKey("/plain/api/x", devKey))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(RequestWithKey("/dev/orders/api/x", allKey))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(RequestWithKey("/qa/orders/api/x", allKey))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(RequestWithKey("/plain/api/x", allKey))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(RequestWithKey("/dev/orders/api/x", routesKey))).StatusCode);
        using var denied = await client.SendAsync(RequestWithKey("/dev/other/api/x", routesKey));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("This API key can't be used for this address.", await denied.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Minute_limit_answers_429_with_seconds_to_the_next_minute()
    {
        var key = ApiKey.Create();
        var otherKey = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        AddClient(settings, "dev-mobile", [key], requestsPerMinute: "3");
        AddClient(settings, "other-client", [otherKey], requestsPerMinute: "3");
        var clock = new Clock { Now = Utc(2026, 1, 1, 12, 0, 30) };
        using var factory = CreateGateway(settings, clock: clock);
        var client = CreateClient(factory);
        var clients = factory.Services.GetRequiredService<ApiClients>();

        for (var index = 0; index < 3; index++)
        {
            using var allowed = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }

        using var limited = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), limited.Headers.RetryAfter?.Delta);
        Assert.Equal(
            "This API key allows 3 requests a minute. Try again in 30 seconds.",
            await limited.Content.ReadAsStringAsync());

        var clientUsage = clients.UsageOf(clients.All.Single(entry => entry.Name == "dev-mobile"));
        Assert.Equal(new ApiUsage(3, 3), clientUsage);

        using var other = await client.SendAsync(RequestWithKey("/keyed/api/x", otherKey));
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);

        clock.Now = Utc(2026, 1, 1, 12, 0, 58).AddMilliseconds(500);
        using var almost = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(TimeSpan.FromSeconds(2), almost.Headers.RetryAfter?.Delta);

        clock.Now = Utc(2026, 1, 1, 12, 0, 59).AddMilliseconds(999);
        using var last = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(TimeSpan.FromSeconds(1), last.Headers.RetryAfter?.Delta);
        Assert.EndsWith("Try again in 1 second.", await last.Content.ReadAsStringAsync());

        clock.Now = Utc(2026, 1, 1, 12, 1, 0);
        using var nextMinute = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.OK, nextMinute.StatusCode);
        Assert.Equal(new ApiUsage(1, 4), clients.UsageOf(clients.All.Single(entry => entry.Name == "dev-mobile")));
    }

    [Fact]
    public async Task Day_limit_answers_until_midnight_utc_and_the_day_limit_wins_when_both_are_reached()
    {
        var key = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        AddClient(settings, "dev-mobile", [key], requestsPerDay: "3");
        var clock = new Clock { Now = Utc(2026, 1, 1, 23, 57, 0) };

        using (var factory = CreateGateway(settings, clock: clock))
        {
            var client = CreateClient(factory);
            for (var minute = 57; minute <= 59; minute++)
            {
                clock.Now = Utc(2026, 1, 1, 23, minute, 0);
                using var allowed = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
                Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            }

            using var limited = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(60), limited.Headers.RetryAfter?.Delta);
            Assert.Equal(
                "This API key allows 3 requests a day. Try again in 60 seconds.",
                await limited.Content.ReadAsStringAsync());

            clock.Now = Utc(2026, 1, 2, 0, 0, 0);
            using var nextDay = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
            Assert.Equal(HttpStatusCode.OK, nextDay.StatusCode);
        }

        var bothKey = ApiKey.Create();
        var bothSettings = new Dictionary<string, string?>();
        AddRoute(bothSettings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        AddClient(bothSettings, "dev-mobile", [bothKey], requestsPerMinute: "3", requestsPerDay: "3");
        var bothClock = new Clock { Now = Utc(2026, 1, 1, 10, 0, 10) };
        using (var factory = CreateGateway(bothSettings, clock: bothClock))
        {
            var client = CreateClient(factory);
            for (var index = 0; index < 3; index++)
            {
                using var allowed = await client.SendAsync(RequestWithKey("/keyed/api/x", bothKey));
                Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            }

            using var limited = await client.SendAsync(RequestWithKey("/keyed/api/x", bothKey));
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            var untilMidnight = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero) - bothClock.Now;
            Assert.Equal(untilMidnight, limited.Headers.RetryAfter?.Delta);
            Assert.Equal(
                $"This API key allows 3 requests a day. Try again in {(int)untilMidnight.TotalSeconds} seconds.",
                await limited.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Parallel_requests_over_the_limit_let_exactly_the_limit_through()
    {
        var key = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        AddClient(settings, "dev-mobile", [key], requestsPerDay: "50");
        using var factory = CreateGateway(settings, clock: new Clock { Now = Utc(2026, 1, 1, 12, 0, 0) });
        var client = CreateClient(factory);
        var before = backend.Count;

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 200).Select(_ => client.SendAsync(RequestWithKey("/keyed/api/x", key))));

        Assert.Equal(50, responses.Count(response => response.StatusCode == HttpStatusCode.OK));
        Assert.Equal(150, responses.Count(response => response.StatusCode == HttpStatusCode.TooManyRequests));
        Assert.Equal(50, backend.Count - before);
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task Configuration_changes_keep_counts_apply_new_limits_and_refuse_bad_clients()
    {
        var key = ApiKey.Create();
        var newKey = ApiKey.Create();
        var freshKey = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        var provider = new MutableProvider();
        provider.Put("Clients:dev-mobile:Keys:0", ApiKey.Hash(key));
        provider.Put("Clients:dev-mobile:RequestsPerMinute", "5");
        using var factory = CreateGateway(settings, provider, new Clock { Now = Utc(2026, 1, 1, 12, 0, 0) });
        var client = CreateClient(factory);
        var state = factory.Services.GetRequiredService<CheckedConfigProvider>();
        var clients = factory.Services.GetRequiredService<ApiClients>();

        using var first = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var second = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(new ApiUsage(2, 2), clients.UsageOf(clients.All.Single()));

        var before = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("Clients:dev-mobile:RequestsPerMinute", "2");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > before);
        using var limited = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(new ApiUsage(2, 2), clients.UsageOf(clients.All.Single()));

        before = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("Clients:dev-mobile:RequestsPerMinute", "10");
        provider.Put("Clients:new-client:Keys:0", ApiKey.Hash(newKey));
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > before);
        using var added = await client.SendAsync(RequestWithKey("/keyed/api/x", newKey));
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        using var raised = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.OK, raised.StatusCode);
        Assert.Equal(new ApiUsage(3, 3), clients.UsageOf(clients.All.Single(entry => entry.Name == "dev-mobile")));

        provider.Put("ReverseProxy:Routes:bad:ClusterId", "missing");
        provider.Put("ReverseProxy:Routes:bad:Match:Path", "/bad/{**catch-all}");
        provider.Put("Clients:dev-mobile:Keys:0", ApiKey.Hash(freshKey));
        provider.Remove("Clients:new-client:Keys:0");
        Reload(factory);
        await WaitUntilAsync(() => state.State.Refused is not null);
        using var kept = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        using var refused = await client.SendAsync(RequestWithKey("/keyed/api/x", freshKey));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        before = state.State.InUseSince;
        await Task.Delay(20);
        provider.Remove("ReverseProxy:Routes:bad:ClusterId");
        provider.Remove("ReverseProxy:Routes:bad:Match:Path");
        Reload(factory);
        await WaitUntilAsync(() => state.State.Refused is null && state.State.InUseSince > before);
        using var gone = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
        using var accepted = await client.SendAsync(RequestWithKey("/keyed/api/x", freshKey));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task Preflight_goes_through_without_a_key_and_is_not_counted()
    {
        var key = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        AddClient(settings, "dev-mobile", [key], requestsPerMinute: "1");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var clients = factory.Services.GetRequiredService<ApiClients>();
        var before = backend.Count;

        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/keyed/api/x");
        preflight.Headers.TryAddWithoutValidation("Origin", "https://app.example.com");
        preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
        using var response = await client.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("client=;key=;method=OPTIONS", await response.Content.ReadAsStringAsync());
        Assert.Equal(before + 1, backend.Count);
        Assert.Equal(new ApiUsage(0, 0), clients.UsageOf(clients.All.Single()));

        using var options = new HttpRequestMessage(HttpMethod.Options, "/keyed/api/x");
        using var refused = await client.SendAsync(options);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        using var allowed = await client.SendAsync(RequestWithKey("/keyed/api/x", key));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task A_route_that_needs_a_token_and_a_key_refuses_without_a_token_before_counting()
    {
        var key = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "both", "/both/api/{**catch-all}", environment: null, requireToken: true);
        AddClient(settings, "dev-mobile", [key]);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var clients = factory.Services.GetRequiredService<ApiClients>();
        var before = backend.Count;

        using var response = await client.SendAsync(RequestWithKey("/both/api/x", key));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(new ApiUsage(0, 0), clients.UsageOf(clients.All.Single()));
        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Request_log_names_the_client_and_never_the_key()
    {
        var key = ApiKey.Create();
        var logs = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "orders-dev", "/orders/api/{**catch-all}", environment: "dev");
        AddRoute(settings, "orders-qa", "/orders/api/{**catch-all}", environment: "qa");
        AddClient(settings, "dev-mobile", [key], environment: "dev", requestsPerDay: "1");
        using var factory = CreateGateway(settings, logs: logs);
        var client = CreateClient(factory);

        using var ok = await client.SendAsync(RequestWithKey("/dev/orders/api/ok", key));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using var forbidden = await client.SendAsync(RequestWithKey("/qa/orders/api/no", key));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var limited = await client.SendAsync(RequestWithKey("/dev/orders/api/many", key));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        var messages = logs.Select(entry => entry.Message).ToList();
        Assert.Contains(messages, message => Regex.IsMatch(message, @"-> 200 in \d+ ms \[client dev-mobile\]\z"));
        Assert.Contains(messages, message => Regex.IsMatch(message, @"-> 403 in \d+ ms \[client dev-mobile\]\z"));
        Assert.Contains(messages, message => Regex.IsMatch(message, @"-> 429 in \d+ ms \[client dev-mobile\]\z"));
        Assert.DoesNotContain(messages, message => message.Contains(key, StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message => message.Contains(ApiKey.Hash(key), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Status_page_shows_the_api_key_column_and_clients_only_in_development()
    {
        var key = ApiKey.Create();
        var otherKey = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "orders-dev", "/orders/api/{**catch-all}", environment: "dev");
        AddRoute(settings, "orders-qa", "/orders/api/{**catch-all}", environment: "qa");
        AddRoute(settings, "open", "/open/api/{**catch-all}", environment: null, requireApiKey: false);
        AddClient(settings, "dev-mobile", [key], environment: "dev", requestsPerMinute: "2", requestsPerDay: "100");
        AddRoute(settings, "q&a", "/questions/api/{**catch-all}", environment: null);
        AddClient(settings, "unlimited", [otherKey], routes: ["q&a"]);
        var clock = new Clock { Now = Utc(2026, 1, 1, 12, 0, 0) };

        using (var factory = CreateGateway(settings, clock: clock, environment: "Development"))
        {
            var client = CreateClient(factory);
            using var allowed = await client.SendAsync(RequestWithKey("/dev/orders/api/x", key));
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
            var status = await client.GetStringAsync("/gateway/status");

            Assert.Contains("<th>API key</th>", status);
            Assert.Contains("""<td class="ok">required</td>""", status);
            Assert.Contains("""<td class="unknown">none</td>""", status);
            Assert.Contains("<h2>Clients</h2>", status);
            Assert.Matches(
                @"<code>dev-mobile</code></td>\s*<td>dev</td>\s*<td>all</td>\s*<td>1 of 2</td>\s*<td>1 of 100</td>",
                status);
            Assert.Matches(
                @"<code>unlimited</code></td>\s*<td>any</td>\s*<td>q&amp;a</td>\s*<td>0</td>\s*<td>0</td>",
                status);
        }

        var single = new Dictionary<string, string?>();
        AddRoute(single, "orders-dev", "/orders/api/{**catch-all}", environment: "dev");
        AddRoute(single, "orders-qa", "/orders/api/{**catch-all}", environment: "qa");
        AddClient(single, "dev-mobile", [key], environment: "dev");
        using (var factory = CreateGateway(single, clock: clock))
        {
            var client = CreateClient(factory);
            var status = await client.GetStringAsync("/gateway/status");

            Assert.Contains("<th>API key</th>", status);
            Assert.Contains("""<td class="bad">required, but no client may use it: always 401 or 403</td>""", status);
            Assert.DoesNotContain("<h2>Clients</h2>", status);
            Assert.DoesNotContain("dev-mobile", status);
        }
    }

    [Fact]
    public async Task A_request_retried_to_another_backend_is_counted_once()
    {
        var key = ApiKey.Create();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "keyed", "/keyed/api/{**catch-all}", environment: null);
        AddClient(settings, "dev-mobile", [key]);
        settings["ReverseProxy:Clusters:backend:Destinations:d1:Address"] = DeadBackend;
        settings["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = backend.Address;
        settings["ReverseProxy:Clusters:backend:LoadBalancingPolicy"] = "FirstAlphabetical";
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var clients = factory.Services.GetRequiredService<ApiClients>();
        var before = backend.Count;

        using var response = await client.SendAsync(RequestWithKey("/keyed/api/x", key));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(before + 1, backend.Count);
        Assert.Equal(new ApiUsage(1, 1), clients.UsageOf(clients.All.Single()));
    }

    [Fact]
    public void Shown_counts_are_those_of_the_current_minute_and_day()
    {
        var clock = new Clock { Now = Utc(2026, 1, 1, 23, 58, 30) };
        var clients = new ApiClients(clock);
        var client = new ApiClient("dev-mobile", null, [], [ApiKey.Hash("a")], null, null);
        clients.Use([client]);

        clients.Count(client);
        Assert.Equal(new ApiUsage(1, 1), clients.UsageOf(client));

        clock.Now = Utc(2026, 1, 1, 23, 59, 0);
        Assert.Equal(new ApiUsage(0, 1), clients.UsageOf(client));

        clock.Now = Utc(2026, 1, 2, 0, 0, 0);
        Assert.Equal(new ApiUsage(0, 0), clients.UsageOf(client));
    }

    [Fact]
    public void A_removed_client_starts_at_zero_when_it_comes_back()
    {
        var clients = new ApiClients(new Clock { Now = Utc(2026, 1, 1, 12, 0, 0) });
        var client = new ApiClient("dev-mobile", null, [], [ApiKey.Hash("a")], null, null);
        clients.Use([client]);
        clients.Count(client);

        clients.Use([]);
        Assert.Null(clients.Find("a"));

        clients.Use([client]);
        Assert.Equal(new ApiUsage(0, 0), clients.UsageOf(client));
    }

    [Fact]
    public void A_hash_in_capitals_works_too()
    {
        var clients = new ApiClients(TimeProvider.System);
        var client = new ApiClient("dev-mobile", null, [], [ApiKey.Hash("a").ToUpperInvariant()], null, null);
        clients.Use([client]);

        Assert.Same(client, clients.Find("a"));
    }

    [Fact]
    public void ApiKey_creates_unique_keys_and_hashes_as_lower_case_hex()
    {
        var first = ApiKey.Create();
        var second = ApiKey.Create();

        Assert.NotEqual(first, second);
        Assert.StartsWith("zgw_", first);
        Assert.Equal(47, first.Length);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", ApiKey.Hash("abc"));
    }

    private WebApplicationFactory<Program> CreateGateway(
        Dictionary<string, string?>? settings = null,
        MutableProvider? provider = null,
        TimeProvider? clock = null,
        ConcurrentQueue<(LogLevel Level, string Message)>? logs = null,
        string environment = "Test") =>
        new BehaviourGatewayFactory(backend.Address, settings).WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            if (provider is not null)
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.Add(new MutableSource(provider)));
            }

            if (clock is not null)
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(clock);
                });
            }

            if (logs is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider(logs)));
            }
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static HttpRequestMessage RequestWithKey(string path, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Api-Key", key);
        }

        return request;
    }

    private static void AddRoute(
        Dictionary<string, string?> settings,
        string id,
        string path,
        string? environment,
        bool requireApiKey = true,
        bool requireToken = false)
    {
        settings[$"ReverseProxy:Routes:{id}:ClusterId"] = "backend";
        settings[$"ReverseProxy:Routes:{id}:Match:Path"] = path;
        if (environment is not null)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:Environment"] = environment;
        }

        if (requireApiKey)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:RequireApiKey"] = "true";
        }

        if (requireToken)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:RequireToken"] = "true";
        }
    }

    private static void AddClient(
        Dictionary<string, string?> settings,
        string name,
        string[] keys,
        string? environment = null,
        string[]? routes = null,
        string? requestsPerMinute = null,
        string? requestsPerDay = null)
    {
        for (var index = 0; index < keys.Length; index++)
        {
            settings[$"Clients:{name}:Keys:{index}"] = ApiKey.Hash(keys[index]);
        }

        if (environment is not null)
        {
            settings[$"Clients:{name}:Environment"] = environment;
        }

        if (routes is not null)
        {
            for (var index = 0; index < routes.Length; index++)
            {
                settings[$"Clients:{name}:Routes:{index}"] = routes[index];
            }
        }

        if (requestsPerMinute is not null)
        {
            settings[$"Clients:{name}:RequestsPerMinute"] = requestsPerMinute;
        }

        if (requestsPerDay is not null)
        {
            settings[$"Clients:{name}:RequestsPerDay"] = requestsPerDay;
        }
    }

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute, int second) =>
        new(year, month, day, hour, minute, second, TimeSpan.Zero);

    private static void Reload(WebApplicationFactory<Program> factory) =>
        ((IConfigurationRoot)factory.Services.GetRequiredService<IConfiguration>()).Reload();

    private static async Task WaitUntilAsync(Func<bool> condition, int seconds = 5)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("The expected state did not happen in time.");
            }

            await Task.Delay(50);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MutableProvider : ConfigurationProvider
    {
        public void Put(string key, string? value) => Data[key] = value;

        public void Remove(string key) => Data.Remove(key);
    }

    private sealed class MutableSource(MutableProvider provider) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
    }
}
