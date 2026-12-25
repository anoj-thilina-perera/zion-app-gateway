using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class CacheChecksTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Route = "Routes:dev-orders-api:";
    private const string CacheKey = $"{Route}Metadata:CacheSeconds";
    private const string IgnoreKey = $"{Route}Metadata:CacheIgnoreCookies";

    private readonly IConfigValidator _validator = factory.Services.GetRequiredService<IConfigValidator>();

    private static Dictionary<string, string?> Base() => new()
    {
        ["ReverseProxy:Routes:dev-orders-api:ClusterId"] = "dev-orders-api",
        ["ReverseProxy:Routes:dev-orders-api:Match:Path"] = "/orders/{**catch-all}",
        ["ReverseProxy:Routes:dev-orders-api:Metadata:Environment"] = "dev",
        ["ReverseProxy:Clusters:dev-orders-api:Destinations:d1:Address"] = "https://orders-dev.example.com/",
    };

    private CheckedConfig Check(params (string? Key, string? Value)[] changes)
    {
        var settings = Base();
        foreach (var (key, value) in changes)
        {
            if (key is null)
            {
                continue;
            }

            var fullKey = key.StartsWith("Gateway:", StringComparison.Ordinal)
                || key.StartsWith("Redirects:", StringComparison.Ordinal)
                || key.StartsWith("Clients:", StringComparison.Ordinal)
                || key.StartsWith("Cors:", StringComparison.Ordinal)
                || key.StartsWith("Mocks:", StringComparison.Ordinal)
                    ? key
                    : $"ReverseProxy:{key}";
            if (value is null)
            {
                settings.Remove(fullKey);
            }
            else
            {
                settings[fullKey] = value;
            }
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var checks = new ConfigChecks(
            _validator,
            [new GatewayConfigFilter(configuration)],
            BackendAllowlist.From(configuration, new TokenCheckEnvironment("Production")),
            RedirectChecks.From(configuration));
        return checks.Read(configuration, []);
    }

    private static string ValueMessage(string value) =>
        $"Route 'dev-orders-api': CacheSeconds is '{value}'. Use a whole number of seconds from 1 to 86400 (a day).";

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("60 ")]
    [InlineData(" 60")]
    [InlineData("1m")]
    [InlineData("")]
    [InlineData("86401")]
    [InlineData("100000")]
    [InlineData("060")]
    public void Bad_CacheSeconds_value_is_refused_with_one_clear_message(string value)
    {
        var result = Check((CacheKey, value));

        Assert.Equal([ValueMessage(value)], result.Problems);
    }

    [Theory]
    [InlineData("Metadata:RequireToken", "true", "Route 'dev-orders-api' has CacheSeconds and RequireToken, but an answer for one user must not go to another. Remove one of them.")]
    [InlineData("Metadata:RequireApiKey", "true", "Route 'dev-orders-api' has CacheSeconds and RequireApiKey, but an answer for one client must not go to another. Remove one of them.")]
    [InlineData("AuthorizationPolicy", "gateway-token", "Route 'dev-orders-api' has CacheSeconds and AuthorizationPolicy, but an answer for one user must not go to another. Remove one of them.")]
    public void CacheSeconds_with_a_user_or_client_check_is_refused_with_one_clear_message(string key, string value, string expected)
    {
        var result = Check((CacheKey, "60"), ($"{Route}{key}", value));

        Assert.Equal([expected], result.Problems);
    }

    [Fact]
    public void CacheIgnoreCookies_without_CacheSeconds_is_refused_with_one_clear_message()
    {
        var result = Check((IgnoreKey, "true"));

        Assert.Equal(
            ["Route 'dev-orders-api' has CacheIgnoreCookies, but no CacheSeconds, so nothing is cached."],
            result.Problems);
    }

    [Fact]
    public void OutputCachePolicy_is_refused_with_one_clear_message()
    {
        var expected = "Route 'dev-orders-api' has an OutputCachePolicy, which this gateway doesn't use. Set CacheSeconds in Metadata instead.";

        Assert.Equal([expected], Check(($"{Route}OutputCachePolicy", "default")).Problems);
        Assert.Equal([expected], Check((CacheKey, "60"), ($"{Route}OutputCachePolicy", "default")).Problems);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("60")]
    [InlineData("86400")]
    public void Allowed_CacheSeconds_values_are_not_refused(string value)
    {
        Assert.Empty(Check((CacheKey, value)).Problems);
    }

    [Fact]
    public void CacheIgnoreCookies_with_and_without_CacheSeconds_is_fine()
    {
        Assert.Empty(Check((CacheKey, "60"), (IgnoreKey, "true")).Problems);
        Assert.Empty(Check((CacheKey, "60"), (IgnoreKey, "false")).Problems);
        Assert.Empty(Check((IgnoreKey, "false")).Problems);
    }

    [Fact]
    public void CacheSeconds_with_RequireToken_false_or_a_CORS_rule_or_a_mock_is_fine()
    {
        Assert.Empty(Check((CacheKey, "60"), ($"{Route}Metadata:RequireToken", "false")).Problems);
        Assert.Empty(Check((CacheKey, "60"), ($"{Route}Metadata:Cors", "a"), ("Cors:a:Origins:0", "https://app.example.com")).Problems);
        Assert.Empty(Check((CacheKey, "60"), ($"{Route}Metadata:Mock", "a"), ("Mocks:a:Body", "ok")).Problems);
    }

    [Fact]
    public void Two_mistakes_are_both_listed()
    {
        var result = Check(
            (CacheKey, "1m"),
            ($"{Route}Metadata:RequireToken", "true"));

        Assert.Equal(
            [
                ValueMessage("1m"),
                "Route 'dev-orders-api' has CacheSeconds and RequireToken, but an answer for one user must not go to another. Remove one of them.",
            ],
            result.Problems);
    }

    [Fact]
    public void Metadata_names_in_lower_case_work_the_same()
    {
        Assert.Empty(Check(($"{Route}Metadata:cacheseconds", "60")).Problems);
        Assert.Empty(Check(($"{Route}Metadata:cacheseconds", "60"), ($"{Route}Metadata:cacheignorecookies", "true")).Problems);
        Assert.Equal([ValueMessage("1m")], Check(($"{Route}Metadata:cacheseconds", "1m")).Problems);
        Assert.Equal(
            ["Route 'dev-orders-api' has CacheIgnoreCookies, but no CacheSeconds, so nothing is cached."],
            Check(($"{Route}Metadata:cacheignorecookies", "true")).Problems);
    }

    [Fact]
    public async Task Status_page_shows_the_cache_time_per_route()
    {
        var settings = new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:cached:ClusterId"] = "backend",
            ["ReverseProxy:Routes:cached:Match:Path"] = "/cached/{**catch-all}",
            ["ReverseProxy:Routes:cached:Metadata:CacheSeconds"] = "60",
            ["ReverseProxy:Routes:lower:ClusterId"] = "backend",
            ["ReverseProxy:Routes:lower:Match:Path"] = "/lower/{**catch-all}",
            ["ReverseProxy:Routes:lower:Metadata:cacheseconds"] = "60",
            ["ReverseProxy:Routes:plain:ClusterId"] = "backend",
            ["ReverseProxy:Routes:plain:Match:Path"] = "/plain/{**catch-all}",
            ["ReverseProxy:Routes:mocked:ClusterId"] = "backend",
            ["ReverseProxy:Routes:mocked:Match:Path"] = "/mocked/{**catch-all}",
            ["ReverseProxy:Routes:mocked:Metadata:CacheSeconds"] = "60",
            ["ReverseProxy:Routes:mocked:Metadata:Mock"] = "a",
            ["Mocks:a:Body"] = "mocked",
        };
        using var gateway = new BehaviourGatewayFactory("http://127.0.0.1:1/", settings);
        var client = gateway.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var status = await client.GetStringAsync("/gateway/status");

        Assert.EndsWith("<td>60 s</td>", Row(status, "cached"));
        Assert.EndsWith("<td>60 s</td>", Row(status, "lower"));
        Assert.EndsWith("""<td class="unknown">none</td>""", Row(status, "plain"));
        Assert.EndsWith("""<td class="unknown">none</td>""", Row(status, "mocked"));
        Assert.Contains("""<td class="unknown">mock <code>a</code></td>""", Row(status, "mocked"));
    }

    private static string Row(string html, string routeId)
    {
        var start = html.IndexOf($"<tr><td><code>{routeId}</code></td>", StringComparison.Ordinal);
        Assert.True(start >= 0, $"No row for route {routeId}.");
        var end = html.IndexOf("</tr>", start, StringComparison.Ordinal);
        return html[start..end];
    }
}
