using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway.Tests;

/// <summary>Backends for traffic split tests: the old, new and a second new version.</summary>
public sealed class SplitBackends : IAsyncLifetime
{
    private readonly List<WebApplication> _applications = [];

    public string Old { get; private set; } = "";

    public string New { get; private set; } = "";

    public string NewSecond { get; private set; } = "";

    public async Task InitializeAsync()
    {
        Old = await StartAsync("v1");
        New = await StartAsync("v2");
        NewSecond = await StartAsync("v2b");
    }

    public async Task DisposeAsync()
    {
        foreach (var application in _applications)
        {
            await application.DisposeAsync();
        }
    }

    private async Task<string> StartAsync(string name)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var application = builder.Build();
        _applications.Add(application);
        ((IApplicationBuilder)application).Run(async context =>
        {
            switch (context.Request.Path.Value)
            {
                case "/redirect":
                    context.Response.StatusCode = StatusCodes.Status302Found;
                    context.Response.Headers.Location = $"{context.Request.Scheme}://{context.Request.Host}/signed-in";
                    break;
                case "/cookie":
                    context.Response.Headers.Append("Set-Cookie", "session=1; Path=/");
                    break;
                case "/echo":
                    using (var reader = new StreamReader(context.Request.Body))
                    {
                        await context.Response.WriteAsync($"{name} {await reader.ReadToEndAsync()}");
                    }

                    break;
                default:
                    await context.Response.WriteAsync(name);
                    break;
            }
        });
        await application.StartAsync();
        return application.Urls.First() + "/";
    }
}

/// <summary>Tests traffic splitting between two clusters end to end.</summary>
public sealed class SplitTests(SplitBackends backends) : IClassFixture<SplitBackends>
{
    private const string DeadBackend = "http://127.0.0.1:1/";

    [Theory]
    [InlineData(10, "0", "v2")]
    [InlineData(10, "9", "v2")]
    [InlineData(10, "10", "v1")]
    [InlineData(10, "50", "v1")]
    [InlineData(10, "99", "v1")]
    [InlineData(0, "0", "v1")]
    [InlineData(100, "99", "v2")]
    public async Task Cookie_group_picks_the_version(int percent, string group, string expected)
    {
        using var factory = CreateGateway(SplitSettings(percent));
        var client = CreateClient(factory);
        Assert.Equal(expected, await BodyAsync(client, "/shop/api/hello", $"gateway-group={group}"));
    }

    [Fact]
    public async Task Without_a_cookie_the_answer_sets_a_group_that_picks_the_same_version_again()
    {
        using var factory = CreateGateway(SplitSettings(10));
        var client = CreateClient(factory);
        using var response = await client.SendAsync(Get("/shop/api/hello"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = GroupCookie(response);
        Assert.Contains("max-age=2592000", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secure", cookie, StringComparison.OrdinalIgnoreCase);
        var group = GroupOf(cookie);
        Assert.InRange(group, 0, 99);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(group < 10 ? "v2" : "v1", body);

        using var second = await client.SendAsync(Get("/shop/api/hello", CookiePair(cookie)));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(body, await second.Content.ReadAsStringAsync());
        Assert.False(second.Headers.Contains("Set-Cookie"));

        using var secureRequest = Get("/shop/api/hello");
        secureRequest.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        using var secure = await client.SendAsync(secureRequest);
        Assert.Equal(HttpStatusCode.OK, secure.StatusCode);
        Assert.Contains("secure", GroupCookie(secure), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cookie_values_outside_zero_to_ninety_nine_get_a_new_group()
    {
        using var factory = CreateGateway(SplitSettings(100));
        var client = CreateClient(factory);
        string[] values = ["100", "-1", "abc", "", " 5", "1e1"];
        foreach (var value in values)
        {
            using var response = await client.SendAsync(Get("/shop/api/hello", $"gateway-group={value}"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.InRange(GroupOf(GroupCookie(response)), 0, 99);
        }
    }

    [Fact]
    public async Task Requests_without_a_cookie_split_in_the_given_percentage()
    {
        using var factory = CreateGateway(SplitSettings(25));
        var client = CreateClient(factory);
        var secondVersion = 0;
        for (var i = 0; i < 400; i++)
        {
            if (await BodyAsync(client, "/shop/api/hello") == "v2")
            {
                secondVersion++;
            }
        }

        Assert.InRange(secondVersion, 60, 140);
    }

    [Fact]
    public async Task Routes_without_a_split_or_with_a_mock_set_no_group_cookie()
    {
        using (var factory = CreateGateway(new Dictionary<string, string?>()))
        using (var response = await CreateClient(factory).SendAsync(Get("/shop/api/hello")))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }

        var settings = SplitSettings(100);
        settings["Mocks:orders-list:Body"] = "mocked";
        settings["ReverseProxy:Routes:api:Metadata:Mock"] = "orders-list";
        using var mockedFactory = CreateGateway(settings);
        using var mocked = await CreateClient(mockedFactory).SendAsync(Get("/shop/api/hello"));
        Assert.Equal(HttpStatusCode.OK, mocked.StatusCode);
        Assert.Equal("mocked", await mocked.Content.ReadAsStringAsync());
        Assert.False(mocked.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Group_cookie_is_added_next_to_backend_cookies_and_their_paths_are_rewritten()
    {
        using var factory = CreateGateway(SplitSettings(100));
        using var response = await CreateClient(factory).SendAsync(Get("/shop/api/cookie"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookies = SetCookies(response);
        var group = Assert.Single(cookies, cookie => cookie.StartsWith("gateway-group=", StringComparison.Ordinal));
        var session = Assert.Single(cookies, cookie => cookie.StartsWith("session=1", StringComparison.Ordinal));
        Assert.Equal("/", PathOf(group));
        Assert.Equal("/shop", PathOf(session));
    }

    [Theory]
    [InlineData("99")]
    [InlineData("0")]
    public async Task Redirect_stays_under_the_route_prefix_on_both_versions(string group)
    {
        using var factory = CreateGateway(SplitSettings(10));
        using var response = await CreateClient(factory).SendAsync(Get("/shop/api/redirect", $"gateway-group={group}"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/shop/api/signed-in", response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Nobody_notices_when_the_second_cluster_cant_be_reached(int deadBackends)
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var settings = SplitSettings(100);
        settings["ReverseProxy:Clusters:v2:Destinations:v2:Address"] = DeadBackend;
        if (deadBackends == 2)
        {
            settings["ReverseProxy:Clusters:v2:Destinations:v2b:Address"] = DeadBackend;
        }

        using var factory = CreateGateway(settings).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider(messages))));
        var client = CreateClient(factory);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/shop/api/echo") { Content = new StringContent("hello") };
        using var first = await client.SendAsync(request);

        // Every dead backend was tried, and then the route's own cluster got the whole request.
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("v1 hello", await first.Content.ReadAsStringAsync());
        var group = GroupCookie(first);
        Assert.Equal(deadBackends, messages.Count(message => message.Message.Contains("can't be reached", StringComparison.Ordinal)));
        var line = Assert.Single(messages, message => message.Message.Contains("POST /shop/api/echo -> ", StringComparison.Ordinal));
        Assert.DoesNotContain("[split", line.Message);

        // From now on the dead ones aren't tried, until a minute has passed.
        messages.Clear();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("v1", await BodyAsync(client, "/shop/api/hello", CookiePair(group)));
        }

        Assert.DoesNotContain(messages, message => message.Message.Contains("can't be reached", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failover_goes_on_in_the_route_cluster()
    {
        var settings = SplitSettings(100);
        settings["ReverseProxy:Clusters:v2:Destinations:v2:Address"] = DeadBackend;
        settings["ReverseProxy:Clusters:backend:LoadBalancingPolicy"] = "FirstAlphabetical";
        settings["ReverseProxy:Clusters:backend:Destinations:a-dead:Address"] = DeadBackend;
        using var factory = CreateGateway(settings);

        Assert.Equal("v1", await BodyAsync(CreateClient(factory), "/shop/api/hello", "gateway-group=0"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unhealthy_second_cluster_gets_no_requests(bool active)
    {
        using var factory = CreateGateway(SplitSettings(100));
        var client = CreateClient(factory);
        Assert.Equal("v2", await BodyAsync(client, "/shop/api/hello"));

        Assert.True(factory.Services.GetRequiredService<IProxyStateLookup>().TryGetCluster("v2", out var cluster));
        var health = Assert.Single(cluster.DestinationsState.AllDestinations).Health;
        if (active)
        {
            health.Active = DestinationHealth.Unhealthy;
        }
        else
        {
            health.Passive = DestinationHealth.Unhealthy;
        }

        Assert.Equal("v1", await BodyAsync(client, "/shop/api/hello"));
    }

    [Fact]
    public async Task When_both_clusters_cant_be_reached_the_answer_is_502()
    {
        var settings = SplitSettings(100);
        settings["ReverseProxy:Clusters:v2:Destinations:v2:Address"] = DeadBackend;
        settings["ReverseProxy:Clusters:backend:Destinations:d1:Address"] = DeadBackend;
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        for (var i = 0; i < 2; i++)
        {
            using var response = await client.SendAsync(Get("/shop/api/hello"));
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        }
    }

    [Fact]
    public async Task Requests_of_group_zero_use_a_live_backend_of_the_second_cluster()
    {
        var settings = SplitSettings(10);
        settings["ReverseProxy:Clusters:v2:LoadBalancingPolicy"] = "FirstAlphabetical";
        settings["ReverseProxy:Clusters:v2:Destinations:dead:Address"] = DeadBackend;
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal("v2", await BodyAsync(client, "/shop/api/hello", "gateway-group=0"));
        }
    }

    [Fact]
    public async Task Second_cluster_answers_when_the_route_cluster_is_unreachable()
    {
        var settings = SplitSettings(10);
        settings["ReverseProxy:Clusters:backend:Destinations:d1:Address"] = DeadBackend;
        using var factory = CreateGateway(settings);
        Assert.Equal("v2", await BodyAsync(CreateClient(factory), "/shop/api/hello", "gateway-group=0"));
    }

    [Fact]
    public async Task Sticky_sessions_work_in_both_clusters_and_keep_the_chosen_backend()
    {
        var settings = SplitSettings(100);
        settings["ReverseProxy:Clusters:backend:SessionAffinity:Enabled"] = "true";
        settings["ReverseProxy:Clusters:v2:SessionAffinity:Enabled"] = "true";
        settings["ReverseProxy:Clusters:v2:Destinations:v2b:Address"] = backends.NewSecond;
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);
        using var first = await client.SendAsync(Get("/shop/api/hello"));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var cookies = SetCookies(first);
        var group = Assert.Single(cookies, cookie => cookie.StartsWith("gateway-group=", StringComparison.Ordinal));
        var sticky = Assert.Single(cookies, cookie => cookie.StartsWith("sticky-v2=", StringComparison.Ordinal));
        Assert.DoesNotContain(cookies, cookie => cookie.StartsWith("sticky-backend=", StringComparison.Ordinal));
        var body = await first.Content.ReadAsStringAsync();
        var cookieHeader = $"{CookiePair(group)}; {CookiePair(sticky)}";
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(body, await BodyAsync(client, "/shop/api/hello", cookieHeader));
        }
    }

    [Fact]
    public async Task Changes_apply_without_a_restart()
    {
        var provider = new MutableProvider();
        provider.Put("ReverseProxy:Clusters:v2:Destinations:v2:Address", backends.New);
        provider.Put("ReverseProxy:Routes:api:Metadata:SplitCluster", "v2");
        provider.Put("ReverseProxy:Routes:api:Metadata:SplitPercent", "0");
        using var factory = CreateGateway(new Dictionary<string, string?>()).WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.Add(new MutableSource(provider))));
        var client = CreateClient(factory);
        var state = factory.Services.GetRequiredService<CheckedConfigProvider>();
        Assert.Equal("v1", await BodyAsync(client, "/shop/api/hello", "gateway-group=0"));

        var previous = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("ReverseProxy:Routes:api:Metadata:SplitPercent", "100");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > previous);
        Assert.Equal("v2", await BodyAsync(client, "/shop/api/hello", "gateway-group=0"));

        previous = state.State.InUseSince;
        await Task.Delay(20);
        provider.Remove("ReverseProxy:Routes:api:Metadata:SplitCluster");
        provider.Remove("ReverseProxy:Routes:api:Metadata:SplitPercent");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > previous);
        Assert.Equal("v1", await BodyAsync(client, "/shop/api/hello", "gateway-group=0"));
    }

    [Fact]
    public async Task Cache_works_next_to_a_split_route_and_the_group_cookie_alone_does_not_stop_it()
    {
        var settings = SplitSettings(100);
        settings.Remove("ReverseProxy:Routes:api:Metadata:SplitCluster");
        settings.Remove("ReverseProxy:Routes:api:Metadata:SplitPercent");
        settings["ReverseProxy:Routes:ui:Metadata:SplitCluster"] = "v2";
        settings["ReverseProxy:Routes:ui:Metadata:SplitPercent"] = "100";
        settings["ReverseProxy:Routes:api:Metadata:CacheSeconds"] = "60";
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        Assert.True(await SecondHasAgeAsync(client, "/shop/api/one", "gateway-group=5"));
        Assert.False(await SecondHasAgeAsync(client, "/shop/api/two", "gateway-group=5; a=1"));
        Assert.False(await SecondHasAgeAsync(client, "/shop/api/three", "gateway-group=abc"));
        Assert.False(await SecondHasAgeAsync(client, "/shop/api/four", "a=1; gateway-group=5"));
    }

    [Fact]
    public async Task Request_log_names_the_second_cluster_only_when_it_answered()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var factory = CreateGateway(SplitSettings(10)).WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider(messages))));
        var client = CreateClient(factory);
        Assert.Equal("v2", await BodyAsync(client, "/shop/api/new", "gateway-group=0"));
        Assert.Equal("v1", await BodyAsync(client, "/shop/api/old", "gateway-group=99"));

        var newLine = Assert.Single(messages, message => message.Message.Contains("GET /shop/api/new -> ", StringComparison.Ordinal));
        Assert.EndsWith(" [split v2]", newLine.Message);
        var oldLine = Assert.Single(messages, message => message.Message.Contains("GET /shop/api/old -> ", StringComparison.Ordinal));
        Assert.DoesNotContain("[split", oldLine.Message);
    }

    [Fact]
    public async Task Api_key_check_runs_before_the_split_and_sets_no_group_cookie()
    {
        var key = ApiKey.Create();
        var settings = SplitSettings(10);
        settings["ReverseProxy:Routes:api:Metadata:RequireApiKey"] = "true";
        settings["Clients:limited:Keys:0"] = ApiKey.Hash(key);
        using var factory = CreateGateway(settings);
        var client = CreateClient(factory);

        using (var response = await client.SendAsync(Get("/shop/api/hello")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"));
        }

        using var request = Get("/shop/api/hello", "gateway-group=0");
        request.Headers.TryAddWithoutValidation("X-Api-Key", key);
        using var allowed = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("v2", await allowed.Content.ReadAsStringAsync());
    }

    private WebApplicationFactory<Program> CreateGateway(Dictionary<string, string?> settings) =>
        new BehaviourGatewayFactory(backends.Old, settings);

    private Dictionary<string, string?> SplitSettings(int percent) =>
        new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:api:Metadata:SplitCluster"] = "v2",
            ["ReverseProxy:Routes:api:Metadata:SplitPercent"] = percent.ToString(CultureInfo.InvariantCulture),
            ["ReverseProxy:Clusters:v2:Destinations:v2:Address"] = backends.New,
        };

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

    private static HttpRequestMessage Get(string path, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        return request;
    }

    private static async Task<string> BodyAsync(HttpClient client, string path, string? cookie = null)
    {
        using var request = Get(path, cookie);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<bool> SecondHasAgeAsync(HttpClient client, string path, string cookie)
    {
        using (var first = await client.SendAsync(Get(path, cookie)))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        using var second = await client.SendAsync(Get(path, cookie));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        return second.Headers.Contains("Age");
    }

    private static string[] SetCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.ToArray()
            : [];

    private static string GroupCookie(HttpResponseMessage response) =>
        Assert.Single(SetCookies(response), cookie => cookie.StartsWith("gateway-group=", StringComparison.Ordinal));

    private static string CookiePair(string setCookie) => setCookie.Split(';')[0];

    private static int GroupOf(string setCookie) =>
        int.Parse(CookiePair(setCookie)["gateway-group=".Length..], CultureInfo.InvariantCulture);

    private static string PathOf(string setCookie) =>
        Regex.Match(setCookie, "path=[^;]+", RegexOptions.IgnoreCase).Value["path=".Length..];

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
