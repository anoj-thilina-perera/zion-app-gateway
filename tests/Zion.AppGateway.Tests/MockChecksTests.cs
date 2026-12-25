using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class MockChecksTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly IConfigValidator _validator = factory.Services.GetRequiredService<IConfigValidator>();

    private static Dictionary<string, string?> Base() => new()
    {
        ["ReverseProxy:Routes:dev-orders-api:ClusterId"] = "dev-orders-api",
        ["ReverseProxy:Routes:dev-orders-api:Match:Path"] = "/orders/{**catch-all}",
        ["ReverseProxy:Routes:dev-orders-api:Metadata:Environment"] = "dev",
        ["ReverseProxy:Routes:dev-orders-api:Metadata:Mock"] = "a",
        ["ReverseProxy:Clusters:dev-orders-api:Destinations:d1:Address"] = "https://orders-dev.example.com/",
        ["Mocks:a:Body"] = "ok",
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

    private static IReadOnlyList<string> JsonProblems(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        return MockChecks.Problems(configuration.GetSection("Mocks:a")).ToList();
    }

    [Theory]
    [InlineData("Mocks:a:Satus", "200", "Mock 'a' has an unknown setting 'Satus'. Known settings: Status, Headers, Body.")]
    [InlineData("Mocks:a b:Body", "ok", "Mock 'a b': use only letters, digits, '.', '_' and '-' in the name, at most 64.")]
    [InlineData("Mocks:a:Status", "302", "Mock 'a': Status is '302'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.")]
    [InlineData("Mocks:a:Status", "199", "Mock 'a': Status is '199'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.")]
    [InlineData("Mocks:a:Status", "300", "Mock 'a': Status is '300'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.")]
    [InlineData("Mocks:a:Status", "399", "Mock 'a': Status is '399'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.")]
    [InlineData("Mocks:a:Status", "600", "Mock 'a': Status is '600'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.")]
    [InlineData("Mocks:a:Status", "0204", "Mock 'a': Status is '0204'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.")]
    [InlineData("Mocks:a:Status", " 200", "Mock 'a': Status is ' 200'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.")]
    [InlineData("Mocks:a:Status", "200\n", "Mock 'a': Status is '200\n'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.")]
    [InlineData("Mocks:a:Headers:X Total", "1", "Mock 'a': 'X Total' is not a header name.")]
    [InlineData("Mocks:a:Headers:Connection", "close", "Mock 'a': the gateway sets the header 'Connection' itself. Remove it.")]
    [InlineData("Mocks:a:Headers:Content-Length", "2", "Mock 'a': the gateway sets the header 'Content-Length' itself. Remove it.")]
    [InlineData("Mocks:a:Headers:Keep-Alive", "timeout=5", "Mock 'a': the gateway sets the header 'Keep-Alive' itself. Remove it.")]
    [InlineData("Mocks:a:Headers:Transfer-Encoding", "chunked", "Mock 'a': the gateway sets the header 'Transfer-Encoding' itself. Remove it.")]
    [InlineData("Mocks:a:Headers:Upgrade", "h2c", "Mock 'a': the gateway sets the header 'Upgrade' itself. Remove it.")]
    [InlineData("Mocks:a:Headers:X-Gateway-Mock", "other", "Mock 'a': the gateway sets the header 'X-Gateway-Mock' itself. Remove it.")]
    [InlineData("Mocks:a:Headers:content-length", "2", "Mock 'a': the gateway sets the header 'content-length' itself. Remove it.")]
    [InlineData("Mocks:a:Headers:Access-Control-Allow-Origin", "https://app.example.com", "Mock 'a': remove the header 'Access-Control-Allow-Origin' and add a CORS rule to the route instead.")]
    [InlineData("Mocks:a:Headers:access-control-allow-origin", "https://app.example.com", "Mock 'a': remove the header 'access-control-allow-origin' and add a CORS rule to the route instead.")]
    [InlineData("Mocks:a:Headers:X-A", "a\nb", "Mock 'a': the header 'X-A' has a character that can't be sent, such as a line break or 'é'. Use plain ASCII.")]
    [InlineData("Mocks:a:Headers:X-A", "café", "Mock 'a': the header 'X-A' has a character that can't be sent, such as a line break or 'é'. Use plain ASCII.")]
    public void Bad_mock_setting_is_refused_with_one_clear_message(string key, string value, string expected)
    {
        var result = Check((key, value));

        Assert.Equal([expected], result.Problems);
    }

    [Fact]
    public void Mock_name_longer_than_64_is_refused()
    {
        var name = new string('a', 65);

        var problems = Check(($"Mocks:{name}:Body", "ok")).Problems;

        Assert.Equal([$"Mock '{name}': use only letters, digits, '.', '_' and '-' in the name, at most 64."], problems);
    }

    [Fact]
    public void Mock_as_a_single_text_is_refused()
    {
        var problems = JsonProblems("{\"Mocks\":{\"a\":\"Down\"}}");

        Assert.Equal(["Mock 'a' must be an object, such as { \"Status\": \"503\", \"Body\": \"...\" }."], problems);
    }

    [Fact]
    public void Headers_as_a_single_text_is_refused()
    {
        var problems = JsonProblems("{\"Mocks\":{\"a\":{\"Headers\":\"X-Total-Count: 2\"}}}");

        Assert.Equal(["Mock 'a': Headers must be names and values, such as { \"X-Total-Count\": \"2\" }."], problems);
    }

    [Theory]
    [InlineData("{\"Mocks\":{\"a\":{\"Headers\":{\"X-A\":[\"1\",\"2\"]}}}}")]
    [InlineData("{\"Mocks\":{\"a\":{\"Headers\":{\"X-A\":{\"b\":\"1\"}}}}}")]
    public void Header_with_children_is_refused(string json)
    {
        Assert.Equal(["Mock 'a': the header 'X-A' must be a single text."], JsonProblems(json));
    }

    [Theory]
    [InlineData("{\"Mocks\":{\"a\":{\"Body\":{\"id\":1}}}}")]
    [InlineData("{\"Mocks\":{\"a\":{\"Body\":[1,2]}}}")]
    public void Body_with_children_is_refused(string json)
    {
        Assert.Equal(
            ["Mock 'a': Body can be JSON only in routes.dev.json or routes.qa.json. Write it as a text here."],
            JsonProblems(json));
    }

    [Theory]
    [InlineData("204")]
    [InlineData("205")]
    public void Body_with_status_204_or_205_is_refused(string status)
    {
        var result = Check(("Mocks:a:Status", status));

        Assert.Equal(
            [$"Mock 'a': an answer with status {status} can't have a Body. Remove it, or use another status."],
            result.Problems);
    }

    [Fact]
    public void Only_the_first_header_problem_is_listed()
    {
        var problems = JsonProblems("{\"Mocks\":{\"a\":{\"Headers\":{\"Connection\":\"a\\nb\"}}}}");

        Assert.Equal(["Mock 'a': the gateway sets the header 'Connection' itself. Remove it."], problems);
    }

    [Theory]
    [InlineData("200")]
    [InlineData("299")]
    [InlineData("400")]
    [InlineData("599")]
    public void Allowed_status_edges_are_not_refused(string status)
    {
        Assert.Empty(Check(("Mocks:a:Status", status)).Problems);
    }

    [Fact]
    public void Mock_with_only_a_body_is_fine()
    {
        Assert.Empty(Check().Problems);
    }

    [Fact]
    public void Setting_names_in_lower_case_are_fine()
    {
        Assert.Empty(Check(("Mocks:a:status", "200"), ("Mocks:a:headers:x-a", "1")).Problems);
    }

    [Fact]
    public void Empty_body_with_204_is_fine()
    {
        Assert.Empty(Check(("Mocks:a:Status", "204"), ("Mocks:a:Body", "")).Problems);
        Assert.Empty(Check(("Mocks:a:Status", "204"), ("Mocks:a:Body", null)).Problems);
    }

    [Theory]
    [InlineData("Content-Type", "text/html; charset=utf-8")]
    [InlineData("Cache-Control", "max-age=60")]
    [InlineData("Location", "https://example.com/orders")]
    public void Header_setting_is_allowed(string name, string value)
    {
        Assert.Empty(Check(($"Mocks:a:Headers:{name}", value)).Problems);
    }

    [Theory]
    [InlineData("hello world")]
    [InlineData("{\"id\":1}")]
    public void Body_text_is_fine(string body)
    {
        Assert.Empty(Check(("Mocks:a:Body", body)).Problems);
    }

    [Fact]
    public void Two_routes_can_use_the_same_mock()
    {
        var result = Check(
            ("Routes:dev-other:ClusterId", "dev-orders-api"),
            ("Routes:dev-other:Match:Path", "/other/{**catch-all}"),
            ("Routes:dev-other:Metadata:Mock", "a"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void A_mock_that_no_route_uses_is_fine()
    {
        Assert.Empty(Check(("Mocks:b:Body", "unused")).Problems);
    }

    [Fact]
    public void Mock_name_in_another_case_is_the_same_mock()
    {
        Assert.Empty(Check(("Routes:dev-orders-api:Metadata:Mock", "A")).Problems);
    }

    [Theory]
    [InlineData("missing", "Route 'dev-orders-api' uses the mock 'missing', which doesn't exist.")]
    [InlineData("", "Route 'dev-orders-api' uses the mock '', which doesn't exist.")]
    [InlineData(" ", "Route 'dev-orders-api' uses the mock ' ', which doesn't exist.")]
    public void Route_with_a_missing_mock_is_refused(string name, string expected)
    {
        var result = Check(("Routes:dev-orders-api:Metadata:Mock", name));

        Assert.Equal([expected], result.Problems);
    }

    [Fact]
    public void Two_mistakes_in_one_mock_are_both_listed()
    {
        var result = Check(
            ("Mocks:a:Status", "302"),
            ("Mocks:a:Headers:X Total", "1"));

        Assert.Equal(
            [
                "Mock 'a': Status is '302'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.",
                "Mock 'a': 'X Total' is not a header name.",
            ],
            result.Problems);
    }
}
