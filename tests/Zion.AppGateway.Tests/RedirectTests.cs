using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Zion.AppGateway.Tests;

/// <summary>Tests the redirect rules from the route files, end to end and for Location itself.</summary>
public sealed class RedirectTests(BehaviourBackend backend) : IClassFixture<BehaviourBackend>
{
    [Fact]
    public async Task A_rule_redirects_its_path_and_keeps_the_rest()
    {
        using var factory = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:docs:Path"] = "/old-docs/{**catch-all}",
            ["Redirects:docs:Target"] = "https://docs.example.com/{**catch-all}",
        });
        var client = CreateClient(factory);

        var guide = await client.GetAsync("/old-docs/guide/start");
        Assert.Equal(HttpStatusCode.Found, guide.StatusCode);
        Assert.Equal("https://docs.example.com/guide/start", guide.Headers.Location?.ToString());

        var bare = await client.GetAsync("/old-docs");
        Assert.Equal(HttpStatusCode.Found, bare.StatusCode);
        Assert.Equal("https://docs.example.com/", bare.Headers.Location?.ToString());

        var slash = await client.GetAsync("/old-docs/");
        Assert.Equal(HttpStatusCode.Found, slash.StatusCode);
        Assert.Equal("https://docs.example.com/", slash.Headers.Location?.ToString());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/old-docstore")).StatusCode);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task The_status_is_used_as_given(int status)
    {
        using var factory = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:docs:Path"] = "/old-docs/{**catch-all}",
            ["Redirects:docs:Target"] = "https://docs.example.com/{**catch-all}",
            ["Redirects:docs:Status"] = status.ToString(),
        });
        var client = CreateClient(factory);

        var response = await client.GetAsync("/old-docs/x");

        Assert.Equal((HttpStatusCode)status, response.StatusCode);
    }

    [Fact]
    public async Task The_query_is_dropped_by_default_and_kept_when_asked()
    {
        using var dropped = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:docs:Path"] = "/old-docs/{**catch-all}",
            ["Redirects:docs:Target"] = "https://docs.example.com/{**catch-all}",
        });
        var droppedClient = CreateClient(dropped);
        var droppedResponse = await droppedClient.GetAsync("/old-docs/guide?token=abc");
        Assert.Equal("https://docs.example.com/guide", droppedResponse.Headers.Location?.ToString());

        using var kept = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:docs:Path"] = "/old-docs/{**catch-all}",
            ["Redirects:docs:Target"] = "https://docs.example.com/{**catch-all}",
            ["Redirects:docs:KeepQuery"] = "true",
        });
        var keptClient = CreateClient(kept);
        var keptResponse = await keptClient.GetAsync("/old-docs/guide?token=abc");
        Assert.Equal("https://docs.example.com/guide?token=abc", keptResponse.Headers.Location?.ToString());
    }

    [Fact]
    public async Task A_rule_for_the_root_does_not_catch_other_paths()
    {
        using var factory = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:root:Path"] = "/",
            ["Redirects:root:Target"] = "/shop/app/",
        });
        var client = CreateClient(factory);

        var root = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Found, root.StatusCode);
        Assert.Equal("/shop/app/", root.Headers.Location?.ToString());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/other")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/shop/api/x")).StatusCode);
    }

    [Fact]
    public async Task The_most_exact_path_wins()
    {
        using var factory = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:old:Path"] = "/old/{**catch-all}",
            ["Redirects:old:Target"] = "https://one.example.com/{**catch-all}",
            ["Redirects:old-api:Path"] = "/old/api/{**catch-all}",
            ["Redirects:old-api:Target"] = "https://two.example.com/{**catch-all}",
            ["Redirects:v1:Path"] = "/shop/api/v1/{**catch-all}",
            ["Redirects:v1:Target"] = "https://v1.example.com/{**catch-all}",
        });
        var client = CreateClient(factory);

        Assert.Equal("https://one.example.com/x", (await client.GetAsync("/old/x")).Headers.Location?.ToString());
        Assert.Equal("https://two.example.com/x", (await client.GetAsync("/old/api/x")).Headers.Location?.ToString());
        Assert.Equal("https://v1.example.com/x", (await client.GetAsync("/shop/api/v1/x")).Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/shop/api/v2")).StatusCode);
    }

    [Fact]
    public async Task Path_mode_puts_the_environment_in_front_of_the_redirect()
    {
        using var factory = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:docs:Environment"] = "dev",
            ["Redirects:docs:Path"] = "/old/{**catch-all}",
            ["Redirects:docs:Target"] = "/new/{**catch-all}",
        });
        var client = CreateClient(factory);

        var response = await client.GetAsync("/dev/old/x");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/dev/new/x", response.Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/old/x")).StatusCode);
    }

    [Fact]
    public async Task Host_mode_redirects_only_for_the_environment_host()
    {
        using var factory = CreateGateway(new Dictionary<string, string?>
        {
            ["Gateway:Hosts:dev"] = "dev.example.com",
            ["Redirects:docs:Environment"] = "dev",
            ["Redirects:docs:Path"] = "/old/{**catch-all}",
            ["Redirects:docs:Target"] = "/new/{**catch-all}",
        });
        var client = CreateClient(factory);

        var request = new HttpRequestMessage(HttpMethod.Get, "/old/x");
        request.Headers.Host = "dev.example.com";
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/new/x", response.Headers.Location?.ToString());

        var other = new HttpRequestMessage(HttpMethod.Get, "/old/x");
        other.Headers.Host = "other.example.com";
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(other)).StatusCode);
    }

    [Fact]
    public async Task A_rule_for_the_bare_path_wins_over_the_bare_path_redirect()
    {
        using var withRule = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:app:Path"] = "/shop/app",
            ["Redirects:app:Target"] = "https://app.example.com/start",
        });
        var withRuleClient = CreateClient(withRule);
        var response = await withRuleClient.GetAsync("/shop/app");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://app.example.com/start", response.Headers.Location?.ToString());

        using var withoutRule = CreateGateway();
        var withoutRuleClient = CreateClient(withoutRule);
        var bare = await withoutRuleClient.GetAsync("/shop/app");
        Assert.Equal(HttpStatusCode.MovedPermanently, bare.StatusCode);
        Assert.Equal("/shop/app/", bare.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Changing_a_running_gateway_updates_the_redirects()
    {
        using var factory = CreateGateway();
        var client = CreateClient(factory);
        var state = factory.Services.GetRequiredService<CheckedConfigProvider>();
        var config = (IConfigurationBuilder)factory.Services.GetRequiredService<IConfiguration>();
        var provider = new MutableProvider();
        provider.Put("Redirects:docs:Path", "/old-docs/{**catch-all}");
        provider.Put("Redirects:docs:Target", "https://docs.example.com/{**catch-all}");

        var before = state.State.InUseSince;
        await Task.Delay(20);
        config.Add(new MutableSource(provider));
        await WaitUntilAsync(() => state.State.InUseSince > before);
        var added = await client.GetAsync("/old-docs/x");
        Assert.Equal("https://docs.example.com/x", added.Headers.Location?.ToString());

        before = state.State.InUseSince;
        await Task.Delay(20);
        provider.Put("Redirects:docs:Target", "https://new.example.com/{**catch-all}");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > before);
        var changed = await client.GetAsync("/old-docs/x");
        Assert.Equal("https://new.example.com/x", changed.Headers.Location?.ToString());

        before = state.State.InUseSince;
        await Task.Delay(20);
        provider.Remove("Redirects:docs:Path");
        provider.Remove("Redirects:docs:Target");
        Reload(factory);
        await WaitUntilAsync(() => state.State.InUseSince > before);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/old-docs/x")).StatusCode);
    }

    [Fact]
    public async Task A_refused_change_leaves_the_old_redirect_in_place()
    {
        using var factory = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:docs:Path"] = "/old-docs/{**catch-all}",
            ["Redirects:docs:Target"] = "https://docs.example.com/{**catch-all}",
        });
        var client = CreateClient(factory);
        var state = factory.Services.GetRequiredService<CheckedConfigProvider>();
        var config = (IConfigurationBuilder)factory.Services.GetRequiredService<IConfiguration>();
        var provider = new MutableProvider();
        provider.Put("ReverseProxy:Routes:bad:ClusterId", "missing");
        provider.Put("ReverseProxy:Routes:bad:Match:Path", "/bad/{**catch-all}");
        provider.Put("Redirects:docs:Target", "https://new.example.com/{**catch-all}");

        config.Add(new MutableSource(provider));
        await WaitUntilAsync(() => state.State.Refused is not null);

        var response = await client.GetAsync("/old-docs/x");
        Assert.Equal("https://docs.example.com/x", response.Headers.Location?.ToString());

        var before = state.State.InUseSince;
        await Task.Delay(20);
        provider.Remove("ReverseProxy:Routes:bad:ClusterId");
        provider.Remove("ReverseProxy:Routes:bad:Match:Path");
        Reload(factory);
        await WaitUntilAsync(() => state.State.Refused is null && state.State.InUseSince > before);
        var changed = await client.GetAsync("/old-docs/x");
        Assert.Equal("https://new.example.com/x", changed.Headers.Location?.ToString());
    }

    [Fact]
    public async Task Post_gets_the_redirect_too()
    {
        using var factory = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:docs:Path"] = "/old-docs/{**catch-all}",
            ["Redirects:docs:Target"] = "https://docs.example.com/{**catch-all}",
        });
        var client = CreateClient(factory);

        var response = await client.PostAsync("/old-docs/x", new StringContent(""));

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://docs.example.com/x", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task The_status_page_lists_the_redirects_encoded()
    {
        using var factory = CreateGateway(new Dictionary<string, string?>
        {
            ["Redirects:q&a:Path"] = "/q&a/{**catch-all}",
            ["Redirects:q&a:Target"] = "https://docs.example.com/{**catch-all}?a=1&b=2",
        });
        var client = CreateClient(factory);

        var status = await client.GetStringAsync("/gateway/status");

        Assert.Contains("<h2>Redirects</h2>", status);
        Assert.Contains("<code>q&amp;a</code>", status);
        Assert.Contains("<code>/q&amp;a/{**catch-all}</code>", status);
        Assert.Contains("https://docs.example.com/{**catch-all}?a=1&amp;b=2", status);
    }

    [Fact]
    public async Task The_status_page_has_no_redirects_heading_without_rules()
    {
        using var factory = CreateGateway();
        var client = CreateClient(factory);

        var status = await client.GetStringAsync("/gateway/status");

        Assert.DoesNotContain("<h2>Redirects</h2>", status);
    }

    [Theory]
    [InlineData("/{**catch-all}", "/evil.com", "", false, "/evil.com")]
    [InlineData("/{**catch-all}", "//evil.com", "", false, "/evil.com")]
    [InlineData("/{**catch-all}", "\\evil.com", "", false, "/%5Cevil.com")]
    [InlineData("https://docs.example.com/{**catch-all}", "a b/é", "", false, "https://docs.example.com/a%20b/%C3%A9")]
    [InlineData("https://docs.example.com/{**catch-all}", null, "", false, "https://docs.example.com/")]
    [InlineData("https://docs.example.com/{**Catch-All}", "a", "", false, "https://docs.example.com/a")]
    [InlineData("https://docs.example.com/{**catch-all}", "a\r\nSet-Cookie:x", "", false, "https://docs.example.com/a%0D%0ASet-Cookie:x")]
    [InlineData("https://docs.example.com/{**catch-all}", "a?b#c", "", false, "https://docs.example.com/a%3Fb%23c")]
    [InlineData("https://docs.example.com/{**catch-all}", "guide/", "", false, "https://docs.example.com/guide/")]
    [InlineData("https://docs.example.com/x?a=1#top", null, "?b=2", true, "https://docs.example.com/x?a=1&b=2#top")]
    [InlineData("https://docs.example.com/x?a=1#top", null, "?b=2", false, "https://docs.example.com/x?a=1#top")]
    public void Location_keeps_the_target_safe(string target, string? rest, string query, bool keepQuery, string expected)
    {
        var rule = new RedirectRule("docs", "/old/{**catch-all}", null, target, 302, keepQuery);

        var location = rule.Location(rest, new QueryString(query));

        Assert.Equal(expected, location);
        Assert.DoesNotContain('\r', location);
        Assert.DoesNotContain('\n', location);
    }

    private WebApplicationFactory<Program> CreateGateway(Dictionary<string, string?>? extra = null) =>
        new BehaviourGatewayFactory(backend.Address, extra)
            .WithWebHostBuilder(b => b.UseSetting("Gateway:AllowedRedirectHosts:0", "*.example.com"));

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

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
