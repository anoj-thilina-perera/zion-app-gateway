using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Zion.AppGateway;

namespace Zion.AppGateway.Tests;

public sealed class FailureHandlingTests(BehaviourBackend backend) : IClassFixture<BehaviourBackend>
{
    private const string DeadBackend = "http://127.0.0.1:1/";

    private HttpClient Client(string backendAddress, Dictionary<string, string?>? extra = null) =>
        new BehaviourGatewayFactory(backendAddress, extra)
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static async Task<string> StatusBodyAsync(HttpClient client)
    {
        var response = await client.GetAsync("/gateway/status");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task Status_shows_unknown_before_requests_unhealthy_after_failure_and_healthy_after_success()
    {
        var deadClient = Client(DeadBackend);
        var unknown = await StatusBodyAsync(deadClient);
        Assert.Contains("<td class=\"unknown\">Unknown</td>", unknown);

        await deadClient.GetAsync("/shop/api/x");
        var unhealthy = await StatusBodyAsync(deadClient);
        Assert.Contains("<td class=\"bad\">Unhealthy</td>", unhealthy);

        var liveClient = Client(backend.Address);
        await liveClient.GetAsync("/shop/api/x");
        var healthy = await StatusBodyAsync(liveClient);
        Assert.Contains("<td class=\"ok\">Healthy</td>", healthy);
    }

    [Fact]
    public async Task Round_robin_skips_a_dead_destination_after_it_fails()
    {
        var client = Client(backend.Address, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:LoadBalancingPolicy"] = "RoundRobin",
            ["ReverseProxy:Clusters:backend:Destinations:d1:Address"] = DeadBackend,
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = backend.Address,
        });

        for (var i = 0; i < 10; i++)
        {
            _ = await client.GetAsync("/shop/api/x");
        }

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 10; i++)
        {
            var response = await client.GetAsync("/shop/api/x");
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.OK, status));
    }

    [Fact]
    public async Task Cluster_that_disables_passive_health_stays_unknown_after_a_failure()
    {
        var client = Client(DeadBackend, new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:HealthCheck:Passive:Enabled"] = "false",
        });

        await client.GetAsync("/shop/api/x");

        var body = await StatusBodyAsync(client);
        Assert.Contains("<td class=\"unknown\">Unknown</td>", body);
    }

    [Fact]
    public async Task Public_pages_hide_backend_addresses_and_error_page_shows_a_reference()
    {
        // DeadBackend's error text contains its address, so a leak would show up here.
        var client = Client(DeadBackend);

        var error = await client.GetAsync("/shop/api/x");
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
        var errorBody = await error.Content.ReadAsStringAsync();
        Assert.Contains("Reference:", errorBody);
        Assert.DoesNotContain("127.0.0.1", errorBody);

        var statusBody = await StatusBodyAsync(client);
        Assert.DoesNotContain("127.0.0.1", statusBody);
    }

    [Fact]
    public async Task Development_pages_show_the_backend_address()
    {
        using var factory = new BehaviourGatewayFactory(DeadBackend)
            .WithWebHostBuilder(b => b.UseEnvironment("Development"));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var error = await client.GetAsync("/shop/api/x");
        var errorBody = await error.Content.ReadAsStringAsync();
        Assert.Contains("127.0.0.1:1", errorBody);

        var statusBody = await StatusBodyAsync(client);
        Assert.Contains("127.0.0.1:1", statusBody);
    }

    [Fact]
    public async Task The_reference_on_the_error_page_is_in_the_failed_requests_log_line()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var factory = new BehaviourGatewayFactory(DeadBackend)
            .WithWebHostBuilder(b => b.ConfigureLogging(l => l.AddProvider(new CollectingLoggerProvider(messages))));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var response = await client.GetAsync("/shop/api/x?access_token=SECRET123");
        var body = await response.Content.ReadAsStringAsync();
        var reference = WebUtility.HtmlDecode(
            Regex.Match(body, "Reference: <code>(.+?)</code>").Groups[1].Value);

        var lines = messages.Select(m => m.Message).ToArray();
        var matching = lines.Where(line => line.Contains(reference, StringComparison.Ordinal)).ToArray();
        Assert.Single(matching);
        Assert.Contains("/shop/api/x -> 502", matching[0]);
        Assert.DoesNotContain(lines, line => line.Contains("SECRET123", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Request_log_has_the_path_but_not_the_query_string()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        using var factory = new BehaviourGatewayFactory(backend.Address)
            .WithWebHostBuilder(b => b.ConfigureLogging(l => l.AddProvider(new CollectingLoggerProvider(messages))));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        await client.GetAsync("/shop/api/x?access_token=SECRET123");

        var lines = messages.Select(m => m.Message).ToArray();
        Assert.Contains(lines, line => line.Contains("/shop/api/x", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("SECRET123", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upload_over_the_limit_returns_413_with_the_size_message()
    {
        using var factory = new BehaviourGatewayFactory(backend.Address)
            .WithWebHostBuilder(b => b
                .UseSetting("Gateway:MaxRequestBodyMB", "1")
                .UseUrls("http://127.0.0.1:0"));
        // Only Kestrel enforces the limit. UseKestrel(0) would still listen on port 5000, so UseUrls picks a free one.
        factory.UseKestrel();
        var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/shop/api/upload")
        {
            Content = new ByteArrayContent(new byte[2 * 1024 * 1024]),
        };
        request.Headers.ExpectContinue = true;

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("larger than this gateway allows", body);
        Assert.DoesNotContain("did not answer", body);
    }

    [Fact]
    public async Task A_request_that_fails_while_its_route_is_picked_returns_500_and_is_logged()
    {
        var messages = new ConcurrentQueue<(LogLevel Level, string Message)>();
        var extra = new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:bothA:ClusterId"] = "backend",
            ["ReverseProxy:Routes:bothA:Match:Path"] = "/both/{**catch-all}",
            ["ReverseProxy:Routes:bothA:Match:Headers:0:Name"] = "X-A",
            ["ReverseProxy:Routes:bothA:Match:Headers:0:Mode"] = "Exists",
            ["ReverseProxy:Routes:bothB:ClusterId"] = "backend",
            ["ReverseProxy:Routes:bothB:Match:Path"] = "/both/{**catch-all}",
            ["ReverseProxy:Routes:bothB:Match:Headers:0:Name"] = "X-B",
            ["ReverseProxy:Routes:bothB:Match:Headers:0:Mode"] = "Exists",
        };
        using var factory = new BehaviourGatewayFactory(backend.Address, extra)
            .WithWebHostBuilder(b => b.ConfigureLogging(l => l.AddProvider(new CollectingLoggerProvider(messages))));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/both/x");
        request.Headers.Add("X-A", "1");
        request.Headers.Add("X-B", "1");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("could not handle this request", body);
        Assert.DoesNotContain("Ambiguous", body);
        var reference = WebUtility.HtmlDecode(
            Regex.Match(body, "Reference: <code>(.+?)</code>").Groups[1].Value);

        var errors = messages.Where(m => m.Level == LogLevel.Error).Select(m => m.Message).ToArray();
        var matching = errors.Where(line => line.Contains("/both/x -> 500", StringComparison.Ordinal)).ToArray();
        Assert.Single(matching);
        // The original text has several lines, but a request gets one line in the log.
        Assert.DoesNotContain("\n", matching[0]);
        Assert.Contains(reference, matching[0]);

        using var devFactory = new BehaviourGatewayFactory(backend.Address, extra)
            .WithWebHostBuilder(b => b.UseEnvironment("Development"));
        var devClient = devFactory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var devRequest = new HttpRequestMessage(HttpMethod.Get, "/both/x");
        devRequest.Headers.Add("X-A", "1");
        devRequest.Headers.Add("X-B", "1");
        var devBody = await (await devClient.SendAsync(devRequest)).Content.ReadAsStringAsync();
        Assert.Contains("Ambiguous", devBody);
    }
}
