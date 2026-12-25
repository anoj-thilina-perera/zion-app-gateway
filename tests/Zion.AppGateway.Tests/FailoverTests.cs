using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Yarp.ReverseProxy.Health;
using Yarp.ReverseProxy.Model;
using Zion.AppGateway;

namespace Zion.AppGateway.Tests;

/// <summary>A backend that answers with its name, records requests and fails on demand.</summary>
public sealed class FailoverBackend(string name) : IAsyncDisposable
{
    private WebApplication? _app;

    public string Name { get; } = name;

    public string Address { get; private set; } = "";

    public ConcurrentQueue<(string Method, string Path, long BodyLength)> Requests { get; } = new();

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        ((IApplicationBuilder)_app).Run(async context =>
        {
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer);
            Requests.Enqueue((context.Request.Method, context.Request.Path.Value ?? "", buffer.Length));
            switch (context.Request.Path.Value)
            {
                case "/abort":
                    context.Abort();
                    break;
                case "/slow":
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(20), context.RequestAborted);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    break;
                case "/unavailable":
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    break;
                default:
                    await context.Response.WriteAsync(Name);
                    break;
            }
        });
        await _app.StartAsync();
        Address = _app.Urls.First() + "/";
    }

    public async Task StopAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}

public sealed class FailoverTests
{
    private const string DeadBackend = "http://127.0.0.1:1/";

    private static WebApplicationFactory<Program> Factory(
        string d1,
        Dictionary<string, string?>? extra = null,
        ConcurrentQueue<(LogLevel Level, string Message)>? messages = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d1:Address"] = d1,
            ["ReverseProxy:Clusters:backend:LoadBalancingPolicy"] = "FirstAlphabetical",
        };
        if (extra is not null)
        {
            foreach (var pair in extra)
            {
                settings[pair.Key] = pair.Value;
            }
        }

        var factory = new BehaviourGatewayFactory(d1, settings);
        return messages is null
            ? factory
            : factory.WithWebHostBuilder(builder =>
                builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider(messages))));
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

    private static async Task<string> StatusBodyAsync(HttpClient client)
    {
        var response = await client.GetAsync("/gateway/status");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static string CookiePair(HttpResponseMessage response)
    {
        var header = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        return header.Split(';')[0];
    }

    [Fact]
    public async Task First_request_goes_to_a_live_backend_when_the_first_is_dead()
    {
        await using var d2 = new FailoverBackend("d2");
        await d2.StartAsync();
        using var factory = Factory(DeadBackend, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
        });
        var client = Client(factory);

        var response = await client.GetAsync("/shop/api/x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("d2", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Post_with_a_large_body_is_sent_once_to_the_live_backend()
    {
        await using var d2 = new FailoverBackend("d2");
        await d2.StartAsync();
        using var factory = Factory(DeadBackend, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
        });
        var client = Client(factory);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/shop/api/upload")
        {
            Content = new ByteArrayContent(new byte[1024 * 1024]),
        };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var recorded = Assert.Single(d2.Requests);
        Assert.Equal("POST", recorded.Method);
        Assert.Equal(1024 * 1024, recorded.BodyLength);
    }

    [Fact]
    public async Task Request_goes_to_the_third_backend_when_the_first_two_are_dead()
    {
        await using var d3 = new FailoverBackend("d3");
        await d3.StartAsync();
        using var factory = Factory(DeadBackend, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = DeadBackend,
            ["ReverseProxy:Clusters:backend:Destinations:d3:Address"] = d3.Address,
        });
        var client = Client(factory);

        var response = await client.GetAsync("/shop/api/x");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("d3", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task All_backends_dead_returns_502_and_logs_only_the_last_handover()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var factory = Factory(DeadBackend, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = DeadBackend,
        }, messages);
        var client = Client(factory);

        var response = await client.GetAsync("/shop/api/x");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("Reference:", await response.Content.ReadAsStringAsync());
        var lines = messages.Where(message => message.Message.Contains("can't be reached", StringComparison.Ordinal)).ToArray();
        Assert.Single(lines);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Aborted_connection_is_not_retried(string method)
    {
        await using var d1 = new FailoverBackend("d1");
        await using var d2 = new FailoverBackend("d2");
        await d1.StartAsync();
        await d2.StartAsync();
        using var factory = Factory(d1.Address, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
        });
        var client = Client(factory);

        using var request = new HttpRequestMessage(new HttpMethod(method), "/shop/api/abort");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Empty(d2.Requests);
    }

    [Fact]
    public async Task Timeout_is_not_retried()
    {
        await using var d1 = new FailoverBackend("d1");
        await using var d2 = new FailoverBackend("d2");
        await d1.StartAsync();
        await d2.StartAsync();
        using var factory = Factory(d1.Address, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
            ["ReverseProxy:Clusters:backend:HttpRequest:ActivityTimeout"] = "00:00:01",
        });
        var client = Client(factory);

        var response = await client.GetAsync("/shop/api/slow");

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Empty(d2.Requests);
    }

    [Fact]
    public async Task Backend_error_response_is_not_retried()
    {
        await using var d1 = new FailoverBackend("d1");
        await using var d2 = new FailoverBackend("d2");
        await d1.StartAsync();
        await d2.StartAsync();
        using var factory = Factory(d1.Address, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
        });
        var client = Client(factory);

        var response = await client.GetAsync("/shop/api/unavailable");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(d2.Requests);
    }

    [Fact]
    public async Task Failed_backend_is_marked_unhealthy_and_later_requests_skip_it()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var d1 = new FailoverBackend("d1");
        await using var d2 = new FailoverBackend("d2");
        await d1.StartAsync();
        await d2.StartAsync();
        using var factory = Factory(d1.Address, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
        }, messages);
        var client = Client(factory);

        for (var i = 0; i < 20; i++)
        {
            var good = await client.GetAsync("/shop/api/x");
            Assert.Equal("d1", await good.Content.ReadAsStringAsync());
        }

        await d1.StopAsync();

        var failedOver = await client.GetAsync("/shop/api/x");
        Assert.Equal(HttpStatusCode.OK, failedOver.StatusCode);
        Assert.Equal("d2", await failedOver.Content.ReadAsStringAsync());

        for (var i = 0; i < 5; i++)
        {
            var response = await client.GetAsync("/shop/api/x");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("d2", await response.Content.ReadAsStringAsync());
        }

        var lines = messages.Where(message => message.Message.Contains("can't be reached", StringComparison.Ordinal)).ToArray();
        Assert.Single(lines);
        Assert.Contains("<td class=\"bad\">Unhealthy</td>", await StatusBodyAsync(client));
    }

    [Fact]
    public async Task Failed_backend_is_not_marked_unhealthy_when_passive_health_is_disabled()
    {
        await using var d1 = new FailoverBackend("d1");
        await using var d2 = new FailoverBackend("d2");
        await d1.StartAsync();
        await d2.StartAsync();
        using var factory = Factory(d1.Address, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
            ["ReverseProxy:Clusters:backend:HealthCheck:Passive:Enabled"] = "false",
        });
        var client = Client(factory);

        for (var i = 0; i < 20; i++)
        {
            await client.GetAsync("/shop/api/x");
        }

        await d1.StopAsync();

        for (var i = 0; i < 6; i++)
        {
            var response = await client.GetAsync("/shop/api/x");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("d2", await response.Content.ReadAsStringAsync());
        }

        Assert.DoesNotContain("<td class=\"bad\">Unhealthy</td>", await StatusBodyAsync(client));
    }

    [Fact]
    public async Task Single_backend_failure_returns_502_without_marking_it_unhealthy()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var d1 = new FailoverBackend("d1");
        await d1.StartAsync();
        using var factory = Factory(d1.Address, null, messages);
        var client = Client(factory);

        for (var i = 0; i < 20; i++)
        {
            await client.GetAsync("/shop/api/x");
        }

        await d1.StopAsync();

        var response = await client.GetAsync("/shop/api/x");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.DoesNotContain(messages, message => message.Message.Contains("can't be reached", StringComparison.Ordinal));
        Assert.DoesNotContain("<td class=\"bad\">Unhealthy</td>", await StatusBodyAsync(client));
    }

    [Fact]
    public async Task Sticky_cookie_is_replaced_when_its_backend_is_dead()
    {
        await using var d1 = new FailoverBackend("d1");
        await using var d2 = new FailoverBackend("d2");
        await d1.StartAsync();
        await d2.StartAsync();
        using var factory = Factory(d1.Address, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
            ["ReverseProxy:Clusters:backend:SessionAffinity:Enabled"] = "true",
            ["ReverseProxy:Clusters:backend:SessionAffinity:Policy"] = "HashCookie",
            ["ReverseProxy:Clusters:backend:SessionAffinity:AffinityKeyName"] = "sticky",
        });
        var client = Client(factory);

        var first = await client.GetAsync("/shop/api/x");
        Assert.Equal("d1", await first.Content.ReadAsStringAsync());
        var oldCookie = CookiePair(first);

        await d1.StopAsync();

        using var retry = new HttpRequestMessage(HttpMethod.Get, "/shop/api/x");
        retry.Headers.Add("Cookie", oldCookie);
        var failedOver = await client.SendAsync(retry);
        Assert.Equal(HttpStatusCode.OK, failedOver.StatusCode);
        Assert.Equal("d2", await failedOver.Content.ReadAsStringAsync());
        var newCookie = CookiePair(failedOver);
        Assert.NotEqual(oldCookie, newCookie);

        using var next = new HttpRequestMessage(HttpMethod.Get, "/shop/api/x");
        next.Headers.Add("Cookie", newCookie);
        var again = await client.SendAsync(next);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("d2", await again.Content.ReadAsStringAsync());
        Assert.False(again.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Sticky_failure_to_dead_backends_has_no_set_cookie()
    {
        using var factory = Factory(DeadBackend, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = DeadBackend,
            ["ReverseProxy:Clusters:backend:SessionAffinity:Enabled"] = "true",
            ["ReverseProxy:Clusters:backend:SessionAffinity:Policy"] = "HashCookie",
            ["ReverseProxy:Clusters:backend:SessionAffinity:AffinityKeyName"] = "sticky",
        });
        var client = Client(factory);

        var response = await client.GetAsync("/shop/api/x");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Sticky_timeout_has_no_set_cookie()
    {
        await using var d1 = new FailoverBackend("d1");
        await using var d2 = new FailoverBackend("d2");
        await d1.StartAsync();
        await d2.StartAsync();
        using var factory = Factory(d1.Address, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
            ["ReverseProxy:Clusters:backend:HttpRequest:ActivityTimeout"] = "00:00:01",
            ["ReverseProxy:Clusters:backend:SessionAffinity:Enabled"] = "true",
            ["ReverseProxy:Clusters:backend:SessionAffinity:Policy"] = "HashCookie",
            ["ReverseProxy:Clusters:backend:SessionAffinity:AffinityKeyName"] = "sticky",
        });
        var client = Client(factory);

        var response = await client.GetAsync("/shop/api/slow");

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Failover_log_line_has_the_backend_cluster_path_and_no_query_string()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var d2 = new FailoverBackend("d2");
        await d2.StartAsync();
        using var factory = Factory(DeadBackend, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
        }, messages);
        var client = Client(factory);

        await client.GetAsync("/shop/api/x?access_token=SECRET123");

        var line = Assert.Single(messages, message => message.Message.Contains("can't be reached", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("d1", line.Message);
        Assert.Contains("backend", line.Message);
        Assert.Contains("/shop/api/x", line.Message);
        Assert.DoesNotContain("SECRET123", line.Message);
    }

    [Fact]
    public async Task Request_log_shows_a_request_that_was_answered_by_another_backend_as_a_success()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        await using var d2 = new FailoverBackend("d2");
        await d2.StartAsync();
        using var factory = Factory(DeadBackend, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
        }, messages);

        await Client(factory).GetAsync("/shop/api/x");

        var line = Assert.Single(messages, message => message.Message.Contains("GET /shop/api/x -> ", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Matches(@"-> 200 in \d+ ms\z", line.Message);
    }

    [Theory]
    [InlineData(null, 60)]
    [InlineData("00:00:05", 60)]
    [InlineData("00:03:00", 180)]
    public async Task Failed_backend_is_paused_for_at_least_a_minute(string? reactivationPeriod, int expectedSeconds)
    {
        await using var d2 = new FailoverBackend("d2");
        await d2.StartAsync();
        var updater = new RecordingHealthUpdater();
        using var factory = Factory(DeadBackend, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = d2.Address,
            ["ReverseProxy:Clusters:backend:HealthCheck:Passive:Enabled"] = "true",
            ["ReverseProxy:Clusters:backend:HealthCheck:Passive:ReactivationPeriod"] = reactivationPeriod,
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IDestinationHealthUpdater>(updater)));

        await Client(factory).GetAsync("/shop/api/x");

        // Once from YARP's own policy and once from the gateway. A shorter pause from either would win.
        var expected = ("d1", DestinationHealth.Unhealthy, TimeSpan.FromSeconds(expectedSeconds));
        Assert.Equal([expected, expected], updater.Passive.Where(entry => entry.Backend == "d1"));
    }

    private sealed class RecordingHealthUpdater : IDestinationHealthUpdater
    {
        public ConcurrentQueue<(string Backend, DestinationHealth Health, TimeSpan Pause)> Passive { get; } = new();

        public void SetPassive(ClusterState cluster, DestinationState destination, DestinationHealth newHealth, TimeSpan reactivationPeriod) =>
            Passive.Enqueue((destination.DestinationId, newHealth, reactivationPeriod));

        public void SetActive(ClusterState cluster, IEnumerable<NewActiveDestinationHealth> newHealthStates)
        {
        }
    }

    public static TheoryData<Exception?, bool> CouldNotConnectCases => new()
    {
        { new HttpRequestException(HttpRequestError.ConnectionError, "failed"), true },
        { new HttpRequestException(HttpRequestError.NameResolutionError, "failed"), true },
        { new HttpRequestException(HttpRequestError.SecureConnectionError, "failed"), true },
        { new OperationCanceledException("timed out", new TimeoutException()), true },
        { new HttpRequestException(HttpRequestError.ResponseEnded, "failed"), false },
        { new HttpRequestException(HttpRequestError.Unknown, "failed"), false },
        { new TaskCanceledException(), false },
        { new IOException(), false },
        { null, false },
    };

    [Theory]
    [MemberData(nameof(CouldNotConnectCases))]
    public void CouldNotConnect_only_accepts_failed_connections(Exception? exception, bool expected)
    {
        Assert.Equal(expected, FailoverMiddleware.CouldNotConnect(exception));
    }
}
