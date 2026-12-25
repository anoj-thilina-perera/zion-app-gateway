using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class StickySessionTests : IAsyncLifetime
{
    private readonly BehaviourBackend _backend = new();

    public Task InitializeAsync() => _backend.InitializeAsync();

    public Task DisposeAsync() => _backend.DisposeAsync();

    private BehaviourGatewayFactory Gateway(params (string Key, string? Value)[] affinity)
    {
        var extra = new Dictionary<string, string?>
        {
            ["ReverseProxy:Clusters:backend:Destinations:d2:Address"] = _backend.Address,
            ["ReverseProxy:Clusters:backend:SessionAffinity:Enabled"] = "true",
        };
        foreach (var (key, value) in affinity)
        {
            extra[$"ReverseProxy:Clusters:backend:SessionAffinity:{key}"] = value;
        }

        return new BehaviourGatewayFactory(_backend.Address, extra);
    }

    private static HttpClient CreateClient(BehaviourGatewayFactory gateway)
    {
        return gateway.CreateClient(new WebApplicationFactoryClientOptions
        {
            HandleCookies = false,
            AllowAutoRedirect = false,
        });
    }

    private static string SetCookie(HttpResponseMessage response)
    {
        return Assert.Single(response.Headers.GetValues("Set-Cookie"));
    }

    [Fact]
    public async Task Session_affinity_gives_the_cluster_its_own_cookie()
    {
        using var gateway = Gateway();
        using var client = CreateClient(gateway);

        var response = await client.GetAsync("/shop/app/hello");
        var cookie = SetCookie(response);

        Assert.StartsWith("sticky-backend=", cookie, StringComparison.Ordinal);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/shop", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Session_affinity_cookie_is_secure_on_https()
    {
        using var gateway = Gateway();
        using var client = CreateClient(gateway);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/shop/app/hello");
        request.Headers.Add("X-Forwarded-Proto", "https");

        var response = await client.SendAsync(request);
        var cookie = SetCookie(response);

        Assert.StartsWith("sticky-backend=", cookie, StringComparison.Ordinal);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Given_affinity_name_and_insecure_cookie_setting_are_kept_on_https()
    {
        using var gateway = Gateway(("AffinityKeyName", "chosen"), ("Cookie:SecurePolicy", "None"));
        using var client = CreateClient(gateway);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/shop/app/hello");
        request.Headers.Add("X-Forwarded-Proto", "https");

        var response = await client.SendAsync(request);
        var cookie = SetCookie(response);

        Assert.StartsWith("chosen=", cookie, StringComparison.Ordinal);
        Assert.DoesNotContain("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Second_request_with_the_cookie_does_not_set_it_again()
    {
        using var gateway = Gateway();
        using var client = CreateClient(gateway);

        var first = await client.GetAsync("/shop/app/hello");
        var cookie = SetCookie(first).Split(';')[0];
        using var request = new HttpRequestMessage(HttpMethod.Get, "/shop/app/hello");
        request.Headers.Add("Cookie", cookie);

        var second = await client.SendAsync(request);

        Assert.False(second.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Filter_fills_in_session_affinity_defaults()
    {
        var filter = new GatewayConfigFilter(new ConfigurationBuilder().Build());

        var safe = await filter.ConfigureClusterAsync(
            new ClusterConfig
            {
                ClusterId = "shop api/v1",
                SessionAffinity = new SessionAffinityConfig { Enabled = true },
            },
            default);
        Assert.Equal("sticky-shop-api-v1", safe.SessionAffinity?.AffinityKeyName);
        Assert.Equal(CookieSecurePolicy.SameAsRequest, safe.SessionAffinity?.Cookie?.SecurePolicy);

        var custom = await filter.ConfigureClusterAsync(
            new ClusterConfig
            {
                ClusterId = "shop",
                SessionAffinity = new SessionAffinityConfig { Enabled = true, Policy = "CustomHeader" },
            },
            default);
        Assert.Null(custom.SessionAffinity?.AffinityKeyName);

        var disabledAffinity = new SessionAffinityConfig { Enabled = false, AffinityKeyName = "x y" };
        var disabled = new ClusterConfig
        {
            ClusterId = "shop",
            HealthCheck = new HealthCheckConfig { Passive = new PassiveHealthCheckConfig() },
            SessionAffinity = disabledAffinity,
        };
        var same = await filter.ConfigureClusterAsync(disabled, default);
        Assert.Same(disabled, same);
        Assert.Same(disabledAffinity, same.SessionAffinity);
    }
}
