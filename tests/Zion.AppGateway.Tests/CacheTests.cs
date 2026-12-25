using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Forwarder;

namespace Zion.AppGateway.Tests;

/// <summary>A backend that counts requests per path and answers differently every time.</summary>
public sealed class CacheBackend : IAsyncLifetime
{
    private readonly ConcurrentDictionary<string, int> _countsByPath = new(StringComparer.Ordinal);
    private WebApplication? _application;
    private int _count;

    /// <summary>Answers with ?hold send their first part and wait for this.</summary>
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Address { get; private set; } = "";

    public int Count => Volatile.Read(ref _count);

    public int CountFor(string path) => _countsByPath.GetValueOrDefault(path);

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _application = builder.Build();
        ((IApplicationBuilder)_application).Run(AnswerAsync);
        await _application.StartAsync();
        Address = _application.Urls.First() + "/";
    }

    public async Task DisposeAsync()
    {
        if (_application is not null)
        {
            await _application.DisposeAsync();
        }
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var number = Interlocked.Increment(ref _count);
        _countsByPath.AddOrUpdate(context.Request.Path.Value ?? "", 1, (_, count) => count + 1);
        var query = context.Request.Query;
        var headers = context.Response.Headers;
        headers["X-Total-Count"] = "42";
        if (query.TryGetValue("cache-control", out var cacheControl))
        {
            headers["Cache-Control"] = cacheControl.ToString();
        }

        if (query.ContainsKey("set-cookie"))
        {
            headers["Set-Cookie"] = "a=b";
        }

        if (query.TryGetValue("vary", out var vary))
        {
            headers["Vary"] = vary.ToString();
        }

        if (query.ContainsKey("etag"))
        {
            headers["ETag"] = "\"answer\"";
        }

        if (query.TryGetValue("status", out var status))
        {
            context.Response.StatusCode = int.Parse(status.ToString());
        }

        context.Response.ContentType = query.TryGetValue("type", out var type) ? type.ToString() : "text/plain";
        if (query.ContainsKey("slow"))
        {
            await Task.Delay(300);
        }

        if (query.ContainsKey("cut"))
        {
            await context.Response.WriteAsync("first part");
            await context.Response.Body.FlushAsync();

            // Without a pause the gateway may not have read the headers yet, and then it answers 502.
            await Task.Delay(100);
            context.Abort();
            return;
        }

        if (query.ContainsKey("hold"))
        {
            await context.Response.WriteAsync("first part");
            await context.Response.Body.FlushAsync();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20));
            return;
        }

        if (query.TryGetValue("size", out var size))
        {
            var length = int.Parse(size.ToString());
            context.Response.ContentLength = length;
            await context.Response.Body.WriteAsync(new byte[length]);
            return;
        }

        if (context.Response.StatusCode == StatusCodes.Status204NoContent)
        {
            return;
        }

        await context.Response.WriteAsync($"answer {number}");
    }
}

/// <summary>Tests the response cache at runtime.</summary>
public sealed class CacheTests(CacheBackend backend) : IClassFixture<CacheBackend>
{
    [Fact]
    public async Task Kept_answers_are_given_again_with_age_and_the_same_headers()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache1/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.CountFor("/cache1/t1");

        using var first = await SendGetAsync(client, "/cache1/t1");
        using var second = await SendGetAsync(client, "/cache1/t1");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(await Body(first), await Body(second));
        Assert.Equal(before + 1, backend.CountFor("/cache1/t1"));
        Assert.Null(Age(first));
        Assert.NotNull(Age(second));
        Assert.Equal(first.Content.Headers.ContentType?.ToString(), second.Content.Headers.ContentType?.ToString());
        Assert.Equal(["42"], HeaderValues(first, "X-Total-Count"));
        Assert.Equal(["42"], HeaderValues(second, "X-Total-Count"));
    }

    [Fact]
    public async Task A_route_without_cache_seconds_is_never_cached()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "plain", "/cache2/{**catch-all}", cacheSeconds: null);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.CountFor("/cache2/t2");

        using var first = await SendGetAsync(client, "/cache2/t2");
        using var second = await SendGetAsync(client, "/cache2/t2");

        Assert.NotEqual(await Body(first), await Body(second));
        Assert.Equal(before + 2, backend.CountFor("/cache2/t2"));
        Assert.Null(Age(first));
        Assert.Null(Age(second));
    }

    [Theory]
    [InlineData("post")]
    [InlineData("head")]
    [InlineData("authorization")]
    [InlineData("x-api-key")]
    [InlineData("range")]
    [InlineData("upgrade")]
    [InlineData("body")]
    [InlineData("cookie")]
    public async Task Requests_that_must_not_use_the_cache_reach_the_backend(string kind)
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache3/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.CountFor("/cache3/t3");

        using var first = await SendSpecialAsync(client, "/cache3/t3", kind);
        using var second = await SendSpecialAsync(client, "/cache3/t3", kind);

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(before + 2, backend.CountFor("/cache3/t3"));
        if (kind != "head")
        {
            Assert.NotEqual(await Body(first), await Body(second));
        }
    }

    [Fact]
    public async Task A_request_with_a_bypass_header_does_not_get_the_plain_copy()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache3b/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.CountFor("/cache3b/t3b");

        using var plain = await SendGetAsync(client, "/cache3b/t3b");
        var copy = await Body(plain);
        using var plainAgain = await SendGetAsync(client, "/cache3b/t3b");
        Assert.Equal(copy, await Body(plainAgain));
        Assert.Equal(before + 1, backend.CountFor("/cache3b/t3b"));

        foreach (var kind in new[] { "authorization", "x-api-key", "range", "cookie" })
        {
            using var special = await SendSpecialAsync(client, "/cache3b/t3b", kind);
            Assert.NotEqual(copy, await Body(special));
        }

        Assert.Equal(before + 5, backend.CountFor("/cache3b/t3b"));
        using var fromCopy = await SendGetAsync(client, "/cache3b/t3b");
        Assert.Equal(copy, await Body(fromCopy));
        Assert.Equal(before + 5, backend.CountFor("/cache3b/t3b"));
    }

    [Theory]
    [InlineData("?status=404")]
    [InlineData("?status=500")]
    [InlineData("?status=201")]
    [InlineData("?status=204")]
    [InlineData("?set-cookie")]
    [InlineData("?cache-control=no-store")]
    [InlineData("?cache-control=no-cache")]
    [InlineData("?cache-control=private")]
    [InlineData("?cache-control=max-age=0")]
    [InlineData("?cache-control=public%2C%20s-maxage%3D0")]
    [InlineData("?cache-control=max-age=abc")]
    [InlineData("?vary=Cookie")]
    [InlineData("?vary=*")]
    [InlineData("?vary=Accept%2C%20X-Mine")]
    [InlineData("?type=text/event-stream")]
    public async Task Answers_that_must_not_be_kept_reach_the_backend_again(string query)
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache4/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var path = "/cache4/t4";
        var before = backend.CountFor(path);

        using var first = await SendGetAsync(client, path + query);
        using var second = await SendGetAsync(client, path + query);

        Assert.Equal(first.StatusCode, second.StatusCode);
        Assert.Equal(before + 2, backend.CountFor(path));
        var firstBody = await Body(first);
        if (firstBody.Length > 0)
        {
            Assert.NotEqual(firstBody, await Body(second));
        }
    }

    [Theory]
    [InlineData("?cache-control=public")]
    [InlineData("?cache-control=max-age=600")]
    [InlineData("?vary=Accept-Encoding")]
    [InlineData("?vary=origin%2C%20accept-language")]
    public async Task Answers_that_may_be_kept_are_given_again(string query)
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache5/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var path = "/cache5/t5";
        var before = backend.CountFor(path);

        using var first = await SendGetAsync(client, path + query);
        using var second = await SendGetAsync(client, path + query);

        Assert.Equal(await Body(first), await Body(second));
        Assert.Equal(before + 1, backend.CountFor(path));
        Assert.Null(Age(first));
        Assert.NotNull(Age(second));
    }

    [Fact]
    public async Task Cache_ignore_cookies_shares_one_copy_but_keeps_no_set_cookie_answer()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache6/{**catch-all}", ignoreCookies: true);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var path = "/cache6/t6";

        using var first = await SendGetAsync(
            client,
            path,
            request => request.Headers.TryAddWithoutValidation("Cookie", "user=one"));
        using var second = await SendGetAsync(
            client,
            path,
            request => request.Headers.TryAddWithoutValidation("Cookie", "user=two"));

        Assert.Equal(await Body(first), await Body(second));
        Assert.Equal(1, backend.CountFor(path));

        var setCookiePath = "/cache6/t6b";
        using var setCookieFirst = await SendGetAsync(
            client,
            setCookiePath + "?set-cookie",
            request => request.Headers.TryAddWithoutValidation("Cookie", "user=one"));
        using var setCookieSecond = await SendGetAsync(
            client,
            setCookiePath + "?set-cookie",
            request => request.Headers.TryAddWithoutValidation("Cookie", "user=two"));

        Assert.NotEqual(await Body(setCookieFirst), await Body(setCookieSecond));
        Assert.Equal(2, backend.CountFor(setCookiePath));
    }

    [Theory]
    [InlineData("query")]
    [InlineData("query-order")]
    [InlineData("query-repeat")]
    [InlineData("query-case")]
    [InlineData("path-case")]
    [InlineData("accept")]
    [InlineData("accept-encoding")]
    [InlineData("accept-language")]
    [InlineData("origin")]
    [InlineData("host")]
    public async Task Each_address_part_gets_its_own_copy(string dimension)
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache7/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using var first = await VariantAsync(client, dimension, 0);
        using var other = await VariantAsync(client, dimension, 1);
        using var again = await VariantAsync(client, dimension, 0);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(await Body(first), await Body(again));
        Assert.NotEqual(await Body(first), await Body(other));
        Assert.Equal(before + 2, backend.Count);
    }

    [Theory]
    [InlineData("1", "")]
    [InlineData("60", "?cache-control=max-age=1")]
    [InlineData("1", "?cache-control=max-age=600")]
    public async Task The_shorter_time_wins(string cacheSeconds, string query)
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache8/{**catch-all}", cacheSeconds: cacheSeconds);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var path = "/cache8/t8";
        var before = backend.CountFor(path);

        using var first = await SendGetAsync(client, path + query);
        await Task.Delay(1300);
        using var second = await SendGetAsync(client, path + query);

        Assert.NotEqual(await Body(first), await Body(second));
        Assert.Equal(before + 2, backend.CountFor(path));
    }

    [Fact]
    public async Task A_cut_answer_is_not_kept()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache9a/{**catch-all}");
        using var factory = CreateGateway(settings);

        // Over a real connection, because the in-memory server never offers such an answer to the cache.
        factory.UseKestrel(0);
        factory.StartServer();
        var client = factory.CreateClient();
        const string path = "/cache9a/t9";
        var before = backend.CountFor(path);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(path + "?cut"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(path + "?cut"));

        Assert.True(backend.CountFor(path) >= before + 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_answer_with_a_proxy_error_is_not_kept(bool failed)
    {
        // Tested directly, because over a connection it depends on timing whether the cache is asked.
        var http = new DefaultHttpContext();
        if (failed)
        {
            http.Features.Set<IForwarderErrorFeature>(new BrokenConnection());
        }

        var context = new OutputCacheContext { HttpContext = http, AllowCacheStorage = true };
        await new CachePolicy(null!).ServeResponseAsync(context, default);

        Assert.Equal(!failed, context.AllowCacheStorage);
    }

    [Fact]
    public async Task An_answer_over_the_size_limit_is_complete_and_not_kept()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache9b/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var path = "/cache9b/t9";
        var before = backend.CountFor(path);

        using var first = await SendGetAsync(client, path + "?size=11000000");
        Assert.Equal(11000000, (await first.Content.ReadAsByteArrayAsync()).Length);
        using var second = await SendGetAsync(client, path + "?size=11000000");
        Assert.Equal(11000000, (await second.Content.ReadAsByteArrayAsync()).Length);

        Assert.Equal(before + 2, backend.CountFor(path));
    }

    [Fact]
    public async Task If_none_match_with_the_copy_etag_gives_304_without_the_backend()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache10/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var path = "/cache10/t10";

        using var first = await SendGetAsync(client, path + "?etag");
        var etag = first.Headers.ETag?.ToString();
        Assert.NotNull(etag);
        using var second = await SendGetAsync(
            client,
            path + "?etag",
            request => request.Headers.TryAddWithoutValidation("If-None-Match", etag));

        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
        Assert.Equal(1, backend.CountFor(path));
    }

    [Fact]
    public async Task A_backend_that_does_not_answer_gives_502_both_times_and_200_after_a_change()
    {
        var provider = new MutableProvider();
        provider.Put("ReverseProxy:Routes:dead:ClusterId", "dead");
        provider.Put("ReverseProxy:Routes:dead:Match:Path", "/cache11/{**catch-all}");
        provider.Put("ReverseProxy:Routes:dead:Metadata:CacheSeconds", "60");
        provider.Put("ReverseProxy:Clusters:dead:Destinations:d1:Address", $"http://127.0.0.1:{FreePort()}/");
        using var factory = CreateGateway(new Dictionary<string, string?>(), provider);
        var client = CreateClient(factory);
        var state = factory.Services.GetRequiredService<CheckedConfigProvider>();

        foreach (var _ in new[] { 1, 2 })
        {
            using var response = await SendGetAsync(client, "/cache11/t11");
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        }

        var previous = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("ReverseProxy:Clusters:dead:Destinations:d1:Address", backend.Address);
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > previous);

        using var fixedResponse = await SendGetAsync(client, "/cache11/t11");
        Assert.Equal(HttpStatusCode.OK, fixedResponse.StatusCode);
    }

    [Fact]
    public async Task An_applied_change_empties_the_cache_and_a_refused_one_keeps_it()
    {
        var provider = new MutableProvider();
        provider.Put("ReverseProxy:Routes:cached:ClusterId", "backend");
        provider.Put("ReverseProxy:Routes:cached:Match:Path", "/cache12/{**catch-all}");
        provider.Put("ReverseProxy:Routes:cached:Metadata:CacheSeconds", "60");
        provider.Put("ReverseProxy:Routes:cached:Metadata:KeepPrefix", "true");
        provider.Put("ReverseProxy:Routes:other:ClusterId", "backend");
        provider.Put("ReverseProxy:Routes:other:Match:Path", "/cache12other/{**catch-all}");
        using var factory = CreateGateway(new Dictionary<string, string?>(), provider);
        var client = CreateClient(factory);
        var state = factory.Services.GetRequiredService<CheckedConfigProvider>();
        var before = backend.CountFor("/cache12/t12");

        using var first = await SendGetAsync(client, "/cache12/t12");
        var firstBody = await Body(first);
        using var copy = await SendGetAsync(client, "/cache12/t12");
        Assert.Equal(firstBody, await Body(copy));
        Assert.Equal(before + 1, backend.CountFor("/cache12/t12"));

        var previous = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("ReverseProxy:Routes:other:Match:Path", "/cache12other2/{**catch-all}");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > previous);

        using var afterChange = await SendGetAsync(client, "/cache12/t12");
        var afterChangeBody = await Body(afterChange);
        Assert.NotEqual(firstBody, afterChangeBody);
        Assert.Equal(before + 2, backend.CountFor("/cache12/t12"));

        provider.Put("ReverseProxy:Routes:bad:ClusterId", "missing");
        provider.Put("ReverseProxy:Routes:bad:Match:Path", "/cache12bad/{**catch-all}");
        Reload(factory);
        await WaitUntilAsync(() => state.State.Refused is not null);

        using var afterRefusal = await SendGetAsync(client, "/cache12/t12");
        Assert.Equal(afterChangeBody, await Body(afterRefusal));
        Assert.Equal(before + 2, backend.CountFor("/cache12/t12"));
    }

    [Fact]
    public async Task A_copy_carries_the_origin_header_of_the_page_that_asked()
    {
        const string allowed = "https://app.example.com";
        const string other = "https://other.example.com";
        var settings = new Dictionary<string, string?>();
        settings["Cors:dev:Origins:0"] = allowed;
        AddRoute(settings, "cached", "/cache13/{**catch-all}");
        settings["ReverseProxy:Routes:cached:Metadata:Cors"] = "dev";
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var path = "/cache13/t13";
        var before = backend.CountFor(path);

        using var allowedFirst = await WithOriginAsync(client, path, allowed);
        using var allowedSecond = await WithOriginAsync(client, path, allowed);
        Assert.Equal([allowed], HeaderValues(allowedFirst, "Access-Control-Allow-Origin"));
        Assert.Equal([allowed], HeaderValues(allowedSecond, "Access-Control-Allow-Origin"));
        Assert.Equal(await Body(allowedFirst), await Body(allowedSecond));
        Assert.Equal(before + 1, backend.CountFor(path));

        using var plainFirst = await SendGetAsync(client, path);
        using var plainSecond = await SendGetAsync(client, path);
        Assert.Empty(HeaderValues(plainFirst, "Access-Control-Allow-Origin"));
        Assert.Empty(HeaderValues(plainSecond, "Access-Control-Allow-Origin"));
        Assert.Equal(await Body(plainFirst), await Body(plainSecond));
        Assert.Equal(before + 2, backend.CountFor(path));

        using var otherFirst = await WithOriginAsync(client, path, other);
        using var otherSecond = await WithOriginAsync(client, path, other);
        Assert.Empty(HeaderValues(otherFirst, "Access-Control-Allow-Origin"));
        Assert.Empty(HeaderValues(otherSecond, "Access-Control-Allow-Origin"));
        Assert.Equal(before + 3, backend.CountFor(path));
    }

    [Fact]
    public async Task The_log_line_of_a_copy_ends_with_the_cache_mark()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache14/{**catch-all}");
        using var factory = CreateGateway(settings)
            .WithWebHostBuilder(builder => builder.ConfigureLogging(
                logging => logging.AddProvider(new CollectingLoggerProvider(messages))));
        var client = CreateClient(factory);

        using var first = await SendGetAsync(client, "/cache14/t14");
        var firstLines = LinesFor(messages, "/cache14/t14");
        Assert.NotEmpty(firstLines);
        Assert.DoesNotContain(firstLines, IsCacheLine);

        using var second = await SendGetAsync(client, "/cache14/t14");
        var secondLines = LinesFor(messages, "/cache14/t14");
        Assert.Contains(secondLines, IsCacheLine);
    }

    [Fact]
    public async Task A_mocked_route_gives_the_mock_response_both_times_without_age()
    {
        var settings = new Dictionary<string, string?>();
        settings["Mocks:mocked:Body"] = "mocked";
        AddRoute(settings, "cached", "/cache15/{**catch-all}", mock: "mocked");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        var before = backend.Count;

        using var first = await SendGetAsync(client, "/cache15/t15");
        using var second = await SendGetAsync(client, "/cache15/t15");

        Assert.Equal("mocked", await Body(first));
        Assert.Equal("mocked", await Body(second));
        Assert.Null(Age(first));
        Assert.Null(Age(second));
        Assert.Equal(before, backend.Count);
    }

    [Fact]
    public async Task Twenty_equal_requests_at_once_all_answer_in_time()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache16/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        var tasks = Enumerable.Range(0, 20).Select(_ => AnswerInTimeAsync(client));
        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task A_long_answer_does_not_hold_up_equal_requests()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache17/{**catch-all}");
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        const string path = "/cache17/t17?hold";
        try
        {
            using var first = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
            using var second = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }
        finally
        {
            backend.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task An_answer_that_may_not_be_kept_writes_no_error_to_the_log()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "cached", "/cache18/{**catch-all}");
        using var factory = CreateGateway(settings).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider(messages))));

        using var response = await SendGetAsync(CreateClient(factory), "/cache18/t18?cache-control=max-age%3D0");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(messages, message => message.Level >= LogLevel.Error);
    }

    private static async Task AnswerInTimeAsync(HttpClient client)
    {
        var watch = Stopwatch.StartNew();
        using var response = await SendGetAsync(client, "/cache16/t16?slow");
        var body = await Body(response);
        watch.Stop();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("answer ", body);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"The request took {watch.Elapsed}.");
    }

    private WebApplicationFactory<Program> CreateGateway(
        Dictionary<string, string?> settings,
        MutableProvider? provider = null) =>
        new BehaviourGatewayFactory(backend.Address, settings).WithWebHostBuilder(builder =>
        {
            if (provider is not null)
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.Add(new MutableSource(provider)));
            }
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

    private static void AddRoute(
        Dictionary<string, string?> settings,
        string id,
        string path,
        string? cacheSeconds = "60",
        string? mock = null,
        bool ignoreCookies = false)
    {
        settings[$"ReverseProxy:Routes:{id}:ClusterId"] = "backend";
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

        if (ignoreCookies)
        {
            settings[$"ReverseProxy:Routes:{id}:Metadata:CacheIgnoreCookies"] = "true";
        }
    }

    private static async Task<HttpResponseMessage> SendGetAsync(
        HttpClient client,
        string path,
        Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        configure?.Invoke(request);
        return await client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> WithOriginAsync(HttpClient client, string path, string origin) =>
        SendGetAsync(client, path, request => request.Headers.TryAddWithoutValidation("Origin", origin));

    private static async Task<HttpResponseMessage> SendSpecialAsync(HttpClient client, string path, string kind)
    {
        var method = kind switch
        {
            "post" => HttpMethod.Post,
            "head" => HttpMethod.Head,
            _ => HttpMethod.Get,
        };
        using var request = new HttpRequestMessage(method, path);
        if (kind == "authorization")
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer token");
        }

        if (kind == "x-api-key")
        {
            request.Headers.TryAddWithoutValidation("X-Api-Key", "key");
        }

        if (kind == "range")
        {
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-4");
        }

        if (kind == "upgrade")
        {
            request.Headers.TryAddWithoutValidation("Upgrade", "websocket");
        }

        if (kind == "body")
        {
            request.Content = new StringContent("body");
        }

        if (kind == "cookie")
        {
            request.Headers.TryAddWithoutValidation("Cookie", "a=1");
        }

        return await client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> VariantAsync(HttpClient client, string dimension, int variant)
    {
        var (firstPath, secondPath, header, firstValue, secondValue) = VariantOf(dimension);
        var path = variant == 0 ? firstPath : secondPath;
        var value = variant == 0 ? firstValue : secondValue;
        if (header is null)
        {
            return SendGetAsync(client, path);
        }

        return header == "Host"
            ? SendGetAsync(client, path, request => request.Headers.Host = value)
            : SendGetAsync(client, path, request => request.Headers.TryAddWithoutValidation(header, value));
    }

    private static (string FirstPath, string SecondPath, string? Header, string? First, string? Second) VariantOf(
        string dimension) =>
        dimension switch
        {
            "query" => ("/cache7/t7?a=1", "/cache7/t7?a=2", null, null, null),
            "query-order" => ("/cache7/t7?a=1&b=2", "/cache7/t7?b=2&a=1", null, null, null),
            "query-repeat" => ("/cache7/t7?a=1&a=2", "/cache7/t7?a=2&a=1", null, null, null),
            "query-case" => ("/cache7/t7?a=1", "/cache7/t7?A=1", null, null, null),
            "path-case" => ("/cache7/t7", "/cache7/T7", null, null, null),
            "accept" => ("/cache7/t7", "/cache7/t7", "Accept", "application/json", "text/plain"),
            "accept-encoding" => ("/cache7/t7", "/cache7/t7", "Accept-Encoding", "gzip", "br"),
            "accept-language" => ("/cache7/t7", "/cache7/t7", "Accept-Language", "en", "de"),
            "origin" => ("/cache7/t7", "/cache7/t7", "Origin", "https://one.example", "https://two.example"),
            "host" => ("/cache7/t7", "/cache7/t7", "Host", "one.example", "two.example"),
            _ => throw new ArgumentOutOfRangeException(nameof(dimension)),
        };

    private static async Task<string> Body(HttpResponseMessage response) => await response.Content.ReadAsStringAsync();

    private static int? Age(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Age", out var values) && int.TryParse(values.First(), out var age) ? age : null;

    private static string[] HeaderValues(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.ToArray() : [];

    private static string[] LinesFor(ConcurrentQueue<(LogLevel Level, string Message)> messages, string path) =>
        messages.Select(entry => entry.Message).Where(line => line.Contains(path, StringComparison.Ordinal)).ToArray();

    private static bool IsCacheLine(string line) => line.EndsWith(" [cache]", StringComparison.Ordinal);

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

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

    private sealed class BrokenConnection : IForwarderErrorFeature
    {
        public ForwarderError Error => ForwarderError.ResponseBodyDestination;

        public Exception? Exception => null;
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
