using System.Text;
using Microsoft.Extensions.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class ServiceListTests
{
    private static (IDictionary<string, string?> Values, IReadOnlyList<string> Problems) Expand(string json) =>
        ServiceList.Expand(new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build());

    private static void AssertValues(Dictionary<string, string?> expected, IDictionary<string, string?> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (var (key, value) in expected)
        {
            Assert.True(actual.TryGetValue(key, out var found), key);
            Assert.Equal(value, found);
        }
    }

    [Fact]
    public void A_service_with_dev_and_qa_is_expanded_completely()
    {
        var (values, problems) = Expand(
            """
            {
              "Services": {
                "shop-api": {
                  "Path": "/shop/api",
                  "Backends": { "dev": "https://shop-api-dev.example.com/", "qa": [ "https://a.example.com/", "https://b.example.com/" ] },
                  "Metadata": { "RequireApiKey": "true" }
                }
              }
            }
            """);

        Assert.Empty(problems);
        AssertValues(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["reverseproxy:routes:dev-shop-api:ClusterId"] = "dev-shop-api",
            ["ReverseProxy:Routes:dev-shop-api:Match:Path"] = "/shop/api/{**catch-all}",
            ["ReverseProxy:Routes:dev-shop-api:Metadata:Environment"] = "dev",
            ["ReverseProxy:Routes:dev-shop-api:Metadata:Service"] = "shop-api",
            ["REVERSEPROXY:ROUTES:dev-shop-api:METADATA:RequireApiKey"] = "true",
            ["ReverseProxy:Clusters:dev-shop-api:Destinations:d1:Address"] = "https://shop-api-dev.example.com/",
            ["ReverseProxy:Routes:qa-shop-api:ClusterId"] = "qa-shop-api",
            ["ReverseProxy:Routes:qa-shop-api:Match:Path"] = "/shop/api/{**catch-all}",
            ["ReverseProxy:Routes:qa-shop-api:Metadata:Environment"] = "qa",
            ["ReverseProxy:Routes:qa-shop-api:Metadata:Service"] = "shop-api",
            ["ReverseProxy:Routes:qa-shop-api:Metadata:RequireApiKey"] = "true",
            ["ReverseProxy:Clusters:qa-shop-api:Destinations:d1:Address"] = "https://a.example.com/",
            ["ReverseProxy:Clusters:qa-shop-api:Destinations:d2:Address"] = "https://b.example.com/",
        }, values);
    }

    [Fact]
    public void A_service_with_only_dev_gives_nothing_for_qa()
    {
        var (values, problems) = Expand(
            """{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/"}}}}""");

        Assert.Empty(problems);
        Assert.Equal(5, values.Count);
        Assert.DoesNotContain(values.Keys, key => key.Contains("qa", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("https://a.example.com/", values["ReverseProxy:Clusters:dev-shop-api:Destinations:d1:Address"]);
    }

    [Fact]
    public void A_list_of_two_addresses_gives_d1_and_d2_in_order()
    {
        var (values, problems) = Expand(
            """{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/","qa":["https://a.example.com/","https://b.example.com/"]}}}}""");

        Assert.Empty(problems);
        Assert.Equal("https://a.example.com/", values["ReverseProxy:Clusters:qa-shop-api:Destinations:d1:Address"]);
        Assert.Equal("https://b.example.com/", values["ReverseProxy:Clusters:qa-shop-api:Destinations:d2:Address"]);
        Assert.False(values.ContainsKey("ReverseProxy:Clusters:qa-shop-api:Destinations:d3:Address"));
    }

    [Fact]
    public void Metadata_is_copied_to_both_routes()
    {
        var (values, problems) = Expand(
            """{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/","qa":"https://b.example.com/"},"Metadata":{"RequireApiKey":"true","Owner":"team"}}}}""");

        Assert.Empty(problems);
        foreach (var environment in new[] { "dev", "qa" })
        {
            var route = $"ReverseProxy:Routes:{environment}-shop-api";
            Assert.Equal("true", values[$"{route}:Metadata:RequireApiKey"]);
            Assert.Equal("team", values[$"{route}:Metadata:Owner"]);
        }
    }

    [Fact]
    public void Upper_case_environment_names_give_the_same_as_lower_case()
    {
        var (upperValues, upperProblems) = Expand(
            """{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"DEV":"https://a.example.com/","QA":"https://b.example.com/"}}}}""");
        var (lowerValues, lowerProblems) = Expand(
            """{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/","qa":"https://b.example.com/"}}}}""");

        Assert.Empty(upperProblems);
        Assert.Empty(lowerProblems);
        AssertValues(new Dictionary<string, string?>(lowerValues, StringComparer.OrdinalIgnoreCase), upperValues);
    }

    [Fact]
    public void Empty_services_and_an_empty_object_give_no_values_and_no_problems()
    {
        var (servicesValues, servicesProblems) = Expand("""{"Services":{}}""");
        var (emptyValues, emptyProblems) = Expand("{}");

        Assert.Empty(servicesValues);
        Assert.Empty(servicesProblems);
        Assert.Empty(emptyValues);
        Assert.Empty(emptyProblems);
    }

    [Theory]
    [InlineData("""{"Services":{"shop-api":{"Pth":"/shop/api","Backends":{"dev":"https://a.example.com/"}}}}""", new[]
    {
        "Service 'shop-api' has an unknown setting 'Pth'. Known settings: Path, Backends, Metadata.",
        "Service 'shop-api' has the Path ''. Write it like '/shop/api', without a wildcard or a last '/'.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"shop/api","Backends":{"dev":"https://a.example.com/"}}}}""", new[]
    {
        "Service 'shop-api' has the Path 'shop/api'. Write it like '/shop/api', without a wildcard or a last '/'.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api/","Backends":{"dev":"https://a.example.com/"}}}}""", new[]
    {
        "Service 'shop-api' has the Path '/shop/api/'. Write it like '/shop/api', without a wildcard or a last '/'.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/{**catch-all}","Backends":{"dev":"https://a.example.com/"}}}}""", new[]
    {
        "Service 'shop-api' has the Path '/shop/{**catch-all}'. Write it like '/shop/api', without a wildcard or a last '/'.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/*","Backends":{"dev":"https://a.example.com/"}}}}""", new[]
    {
        "Service 'shop-api' has the Path '/shop/*'. Write it like '/shop/api', without a wildcard or a last '/'.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/","Backends":{"dev":"https://a.example.com/"}}}}""", new[]
    {
        "Service 'shop-api' has the Path '/'. Write it like '/shop/api', without a wildcard or a last '/'.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop api","Backends":{"dev":"https://a.example.com/"}}}}""", new[]
    {
        "Service 'shop-api' has the Path '/shop api'. Write it like '/shop/api', without a wildcard or a last '/'.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api"}}}""", new[]
    {
        "Service 'shop-api' has no Backends. Write them like { \"dev\": \"https://...\", \"qa\": \"https://...\" }.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{}}}}""", new[]
    {
        "Service 'shop-api' has no Backends. Write them like { \"dev\": \"https://...\", \"qa\": \"https://...\" }.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":"https://a.example.com/"}}}""", new[]
    {
        "Service 'shop-api' has no Backends. Write them like { \"dev\": \"https://...\", \"qa\": \"https://...\" }.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"prod":"https://a.example.com/"}}}}""", new[]
    {
        "Service 'shop-api' has Backends for 'prod'. Only dev and qa are known.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":""}}}}""", new[]
    {
        "Service 'shop-api' has no address for 'dev'. Write one as a text, or several as a list of texts.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":[]}}}}""", new[]
    {
        "Service 'shop-api' has no address for 'dev'. Write one as a text, or several as a list of texts.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":{"url":"https://x/"}}}}}""", new[]
    {
        "Service 'shop-api' has no address for 'dev'. Write one as a text, or several as a list of texts.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":["https://a.example.com/",""]}}}}""", new[]
    {
        "Service 'shop-api' has no address for 'dev'. Write one as a text, or several as a list of texts.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/"},"Metadata":{"Environment":"dev"}}}}""", new[]
    {
        "Service 'shop-api' has Environment in its Metadata, but that comes from Backends. Remove it.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/"},"Metadata":{"Service":"shop-api"}}}}""", new[]
    {
        "Service 'shop-api' has Service in its Metadata, but the gateway sets that itself. Remove it.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/"},"Metadata":{"SplitCluster":"other","SplitPercent":"50"}}}}""", new[]
    {
        "Service 'shop-api' has SplitCluster in its Metadata, but dev and QA need different clusters for that. Write its routes in the route files instead.",
        "Service 'shop-api' has SplitPercent in its Metadata, but dev and QA need different clusters for that. Write its routes in the route files instead.",
    })]
    [InlineData("""{"Services":{"shop-api":{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/"},"Metadata":"true"}}}""", new[]
    {
        "Service 'shop-api' has the Metadata 'true'. Write it like { \"RequireApiKey\": \"true\" }.",
    })]
    [InlineData("""{"Services":"shop-api"}""", new[]
    {
        "services.json has 'Services' as a text or a list. Write it like { \"shop-api\": { ... } }, with the name of each service.",
    })]
    [InlineData("""{"Services":[{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/"}}]}""", new[]
    {
        "services.json has 'Services' as a text or a list. Write it like { \"shop-api\": { ... } }, with the name of each service.",
    })]
    [InlineData("""{"Services":{"shop api":{"Path":"/shop/api","Backends":{"dev":"https://a.example.com/"}}}}""", new[]
    {
        "Service 'shop api' has a name that can't be used. Use letters, digits, '.', '_' and '-'.",
    })]
    [InlineData("""{"ReverseProxy":{"Routes":{}},"Services":{}}""", new[]
    {
        "services.json has a section 'ReverseProxy'. Only 'Services' belongs there.",
    })]
    public void A_service_with_a_problem_reports_the_exact_text(string json, string[] expected)
    {
        var (values, problems) = Expand(json);

        Assert.Equal(expected, problems);
        Assert.Empty(values);
    }

    [Fact]
    public void A_bad_service_adds_nothing_while_a_good_service_is_still_expanded()
    {
        var (values, problems) = Expand(
            """
            {
              "Services": {
                "bad-api": { "Path": "/bad/api", "Backends": { "prod": "https://bad.example.com/" } },
                "good-api": { "Path": "/good/api", "Backends": { "dev": "https://good.example.com/" } }
              }
            }
            """);

        Assert.Equal(["Service 'bad-api' has Backends for 'prod'. Only dev and qa are known."], problems);
        Assert.DoesNotContain(values.Keys, key => key.Contains("bad-api", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("dev-good-api", values["ReverseProxy:Routes:dev-good-api:ClusterId"]);
        Assert.Equal("https://good.example.com/", values["ReverseProxy:Clusters:dev-good-api:Destinations:d1:Address"]);
    }
}
