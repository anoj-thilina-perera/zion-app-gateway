using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class SplitChecksTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private const string Route = "Routes:dev-orders-api:";
    private const string ClusterKey = $"{Route}Metadata:SplitCluster";
    private const string PercentKey = $"{Route}Metadata:SplitPercent";
    private const string CacheKey = $"{Route}Metadata:CacheSeconds";

    private readonly IConfigValidator _validator = factory.Services.GetRequiredService<IConfigValidator>();

    private static Dictionary<string, string?> Base() => new()
    {
        ["ReverseProxy:Routes:dev-orders-api:ClusterId"] = "dev-orders-api",
        ["ReverseProxy:Routes:dev-orders-api:Match:Path"] = "/orders/{**catch-all}",
        ["ReverseProxy:Routes:dev-orders-api:Metadata:Environment"] = "dev",
        ["ReverseProxy:Clusters:dev-orders-api:Destinations:d1:Address"] = "https://orders-dev.example.com/",
        ["ReverseProxy:Clusters:dev-orders-v2:Destinations:d1:Address"] = "https://orders-v2-dev.example.com/",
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
        $"Route 'dev-orders-api': SplitPercent is '{value}'. Use a whole number from 0 to 100.";

    [Theory]
    [InlineData("101")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("10%")]
    [InlineData(" 10")]
    [InlineData("10 ")]
    [InlineData("010")]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("10\n")]
    public void Bad_SplitPercent_value_is_refused_with_one_clear_message(string value)
    {
        var result = Check((ClusterKey, "dev-orders-v2"), (PercentKey, value));

        Assert.Equal([ValueMessage(value)], result.Problems);
    }

    [Theory]
    [InlineData(ClusterKey, "dev-orders-v2", null, null, "Route 'dev-orders-api' has SplitCluster, but no SplitPercent. Set it to a whole number from 0 to 100.")]
    [InlineData(null, null, PercentKey, "10", "Route 'dev-orders-api' has SplitPercent, but no SplitCluster.")]
    [InlineData(ClusterKey, "", PercentKey, "10", "Route 'dev-orders-api' has SplitPercent, but no SplitCluster.")]
    [InlineData(ClusterKey, "  ", PercentKey, "10", "Route 'dev-orders-api' has SplitPercent, but no SplitCluster.")]
    [InlineData(ClusterKey, "dev-orders-v3", PercentKey, "10", "Route 'dev-orders-api' uses the SplitCluster 'dev-orders-v3', which doesn't exist.")]
    [InlineData(ClusterKey, "dev-orders-api", PercentKey, "10", "Route 'dev-orders-api' has the same cluster as ClusterId and SplitCluster. Name another one.")]
    public void One_mistake_is_refused_with_one_clear_message(
        string? key1, string? value1, string? key2, string? value2, string expected)
    {
        var result = Check((key1, value1), (key2, value2));

        Assert.Equal([expected], result.Problems);
    }

    [Fact]
    public void SplitCluster_with_CacheSeconds_is_refused_with_one_clear_message()
    {
        var result = Check((ClusterKey, "dev-orders-v2"), (PercentKey, "10"), (CacheKey, "60"));

        Assert.Equal(
            ["Route 'dev-orders-api' has CacheSeconds and SplitCluster, but a copy would go to users of both versions. Remove one of them."],
            result.Problems);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("10")]
    [InlineData("99")]
    [InlineData("100")]
    public void Allowed_SplitPercent_values_are_not_refused(string value)
    {
        Assert.Empty(Check((ClusterKey, "dev-orders-v2"), (PercentKey, value)).Problems);
    }

    [Fact]
    public void Metadata_names_in_lower_case_work_the_same()
    {
        Assert.Empty(Check(
            ($"{Route}Metadata:splitcluster", "dev-orders-v2"),
            ($"{Route}Metadata:splitpercent", "10")).Problems);
        Assert.Equal(
            [ValueMessage("10%")],
            Check(($"{Route}Metadata:splitcluster", "dev-orders-v2"), ($"{Route}Metadata:splitpercent", "10%")).Problems);
        Assert.Equal(
            ["Route 'dev-orders-api' has SplitPercent, but no SplitCluster."],
            Check(($"{Route}Metadata:splitpercent", "10")).Problems);
    }

    [Fact]
    public void SplitCluster_in_another_case_works_and_is_compared_ignoring_case()
    {
        Assert.Empty(Check((ClusterKey, "DEV-ORDERS-V2"), (PercentKey, "10")).Problems);
        Assert.Equal(
            ["Route 'dev-orders-api' has the same cluster as ClusterId and SplitCluster. Name another one."],
            Check((ClusterKey, "DEV-ORDERS-API"), (PercentKey, "10")).Problems);
    }

    [Fact]
    public void Two_routes_with_the_same_SplitCluster_are_fine()
    {
        var result = Check(
            (ClusterKey, "dev-orders-v2"),
            (PercentKey, "10"),
            ("Routes:dev-orders-other:ClusterId", "dev-orders-api"),
            ("Routes:dev-orders-other:Match:Path", "/orders-other/{**catch-all}"),
            ("Routes:dev-orders-other:Metadata:Environment", "dev"),
            ("Routes:dev-orders-other:Metadata:SplitCluster", "dev-orders-v2"),
            ("Routes:dev-orders-other:Metadata:SplitPercent", "50"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Cluster_only_used_as_a_SplitCluster_is_fine()
    {
        Assert.Empty(Check((ClusterKey, "dev-orders-v2"), (PercentKey, "10")).Problems);
    }

    [Fact]
    public void Mocked_route_with_SplitCluster_and_no_ClusterId_is_fine()
    {
        var result = Check(
            ("Routes:dev-orders-api:ClusterId", null),
            ($"{Route}Metadata:Mock", "a"),
            (ClusterKey, "dev-orders-v2"),
            (PercentKey, "10"),
            ("Mocks:a:Body", "ok"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Two_mistakes_are_both_listed()
    {
        var result = Check((ClusterKey, "dev-orders-v3"), (PercentKey, "10%"));

        Assert.Equal(
            [
                ValueMessage("10%"),
                "Route 'dev-orders-api' uses the SplitCluster 'dev-orders-v3', which doesn't exist.",
            ],
            result.Problems);
    }

    [Fact]
    public async Task Status_page_shows_the_split_cluster_and_its_percent()
    {
        var settings = new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:split:ClusterId"] = "backend",
            ["ReverseProxy:Routes:split:Match:Path"] = "/split/{**catch-all}",
            ["ReverseProxy:Routes:split:Metadata:SplitCluster"] = "backend-v2",
            ["ReverseProxy:Routes:split:Metadata:SplitPercent"] = "10",
            ["ReverseProxy:Routes:plain:ClusterId"] = "backend",
            ["ReverseProxy:Routes:plain:Match:Path"] = "/plain/{**catch-all}",
            ["ReverseProxy:Routes:mocked:ClusterId"] = "backend",
            ["ReverseProxy:Routes:mocked:Match:Path"] = "/mocked/{**catch-all}",
            ["ReverseProxy:Routes:mocked:Metadata:SplitCluster"] = "backend-v2",
            ["ReverseProxy:Routes:mocked:Metadata:SplitPercent"] = "10",
            ["ReverseProxy:Routes:mocked:Metadata:Mock"] = "a",
            ["ReverseProxy:Clusters:backend-v2:Destinations:d1:Address"] = "http://127.0.0.1:1/",
            ["Mocks:a:Body"] = "mocked",
        };
        using var gateway = new BehaviourGatewayFactory("http://127.0.0.1:1/", settings);
        var client = gateway.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var status = await client.GetStringAsync("/gateway/status");

        Assert.Contains("<td><code>backend</code>, 10% <code>backend-v2</code></td>", Row(status, "split"));
        Assert.Contains("<td><code>backend</code></td>", Row(status, "plain"));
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
