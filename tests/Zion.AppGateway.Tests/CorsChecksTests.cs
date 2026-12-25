using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class CorsChecksTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly IConfigValidator _validator = factory.Services.GetRequiredService<IConfigValidator>();

    private static Dictionary<string, string?> Base() => new()
    {
        ["ReverseProxy:Routes:dev-orders-api:ClusterId"] = "dev-orders-api",
        ["ReverseProxy:Routes:dev-orders-api:Match:Path"] = "/orders/{**catch-all}",
        ["ReverseProxy:Routes:dev-orders-api:Metadata:Environment"] = "dev",
        ["ReverseProxy:Routes:dev-orders-api:Metadata:Cors"] = "a",
        ["ReverseProxy:Clusters:dev-orders-api:Destinations:d1:Address"] = "https://orders-dev.example.com/",
        ["Cors:a:Origins:0"] = "https://app.example.com",
        ["Cors:a:Credentials"] = "false",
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
        return CorsChecks.Problems(configuration.GetSection("Cors:a")).ToList();
    }

    [Theory]
    [InlineData("Cors:a:Origin", "x", "CORS rule 'a' has an unknown setting 'Origin'. Known settings: Origins, Credentials, ExposedHeaders.")]
    [InlineData("Cors:a:Origins:0", null, "CORS rule 'a' has no Origins. Add the pages that may call the route, such as 'https://app.example.com'.")]
    [InlineData("Cors:a:Origins:0", "https://app.example.com/", "CORS rule 'a': the origin 'https://app.example.com/' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "https://app.example.com/path", "CORS rule 'a': the origin 'https://app.example.com/path' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "https://app.example.com?x=1", "CORS rule 'a': the origin 'https://app.example.com?x=1' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "https://app.example.com#x", "CORS rule 'a': the origin 'https://app.example.com#x' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "app.example.com", "CORS rule 'a': the origin 'app.example.com' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "ftp://app.example.com", "CORS rule 'a': the origin 'ftp://app.example.com' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "null", "CORS rule 'a': the origin 'null' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "https://*", "CORS rule 'a': the origin 'https://*' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "https://app.*.com", "CORS rule 'a': the origin 'https://app.*.com' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "*.example.com", "CORS rule 'a': the origin '*.example.com' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.")]
    [InlineData("Cors:a:Origins:0", "https://app.example.com:443", "CORS rule 'a': the origin 'https://app.example.com:443' has the default port. Leave it out, as browsers do.")]
    [InlineData("Cors:a:Origins:0", "http://app.example.com:80", "CORS rule 'a': the origin 'http://app.example.com:80' has the default port. Leave it out, as browsers do.")]
    [InlineData("Cors:a:Origins:1", "*", "CORS rule 'a': '*' allows every page, so the other origins do nothing. Use one or the other.")]
    [InlineData("Cors:a:Credentials", "yes", "CORS rule 'a': Credentials is 'yes'. Use 'true' or 'false'.")]
    [InlineData("Cors:a:ExposedHeaders:0", "X Total", "CORS rule 'a': 'X Total' is not a header name.")]
    [InlineData("Cors:a:ExposedHeaders:0", "*", "CORS rule 'a': '*' is not a header name.")]
    public void Bad_rule_setting_is_refused_with_one_clear_message(string key, string? value, string expected)
    {
        var result = Check((key, value));

        Assert.Equal([expected], result.Problems);
    }

    [Theory]
    [InlineData("https://*.com")]
    [InlineData("https://*example.com")]
    [InlineData("https://*.*.example.com")]
    [InlineData("https://m\u00fcnchen.example.com")]
    [InlineData("https://app.example.com:99999")]
    [InlineData("https://app.example.com:")]
    [InlineData("https:/app.example.com")]
    [InlineData("https://app.example.com ")]
    [InlineData("https://app.example.com\\x")]
    [InlineData("http://[0:0:0:0:0:0:0:1]:5173")]
    [InlineData("https://")]
    [InlineData("")]
    public void An_origin_that_a_browser_never_sends_is_refused(string origin)
    {
        var problems = Check(("Cors:a:Origins:0", origin)).Problems;

        Assert.StartsWith($"CORS rule 'a': the origin '{origin}' is not a scheme, host and port", Assert.Single(problems));
    }

    [Fact]
    public void Origins_as_a_single_text_is_refused()
    {
        var problems = JsonProblems("{\"Cors\":{\"a\":{\"Origins\":\"https://app.example.com\"}}}");

        Assert.Equal(["CORS rule 'a': Origins must be a list, such as [ \"...\" ]."], problems);
    }

    [Fact]
    public void Exposed_headers_as_a_single_text_is_refused()
    {
        var problems = JsonProblems(
            "{\"Cors\":{\"a\":{\"Origins\":[\"https://app.example.com\"],\"ExposedHeaders\":\"X-Total-Count\"}}}");

        Assert.Equal(["CORS rule 'a': ExposedHeaders must be a list, such as [ \"...\" ]."], problems);
    }

    [Fact]
    public void Empty_origins_list_from_json_is_refused()
    {
        var problems = JsonProblems("{\"Cors\":{\"a\":{\"Origins\":[]}}}");

        Assert.Equal(
            ["CORS rule 'a' has no Origins. Add the pages that may call the route, such as 'https://app.example.com'."],
            problems);
    }

    [Fact]
    public void Star_with_credentials_is_refused()
    {
        var result = Check(
            ("Cors:a:Origins:0", "*"),
            ("Cors:a:Credentials", "true"));

        Assert.Equal(
            ["CORS rule 'a': '*' can't be combined with Credentials, because every web page could then act as the signed-in user. Name the pages."],
            result.Problems);
    }

    [Theory]
    [InlineData("Cors:a:Origins:0", "*")]
    [InlineData("Cors:a:Origins:0", "https://app.example.com")]
    [InlineData("Cors:a:Origins:1", "https://other.example.com")]
    [InlineData("Cors:a:Origins:0", "https://*.example.com:8443")]
    [InlineData("Cors:a:Origins:0", "http://localhost:5173")]
    [InlineData("Cors:a:Origins:0", "http://[::1]:5173")]
    [InlineData("Cors:a:Origins:0", "http://127.0.0.1:3000")]
    [InlineData("Cors:a:Origins:0", "HTTPS://App.Example.COM")]
    [InlineData("Cors:a:Origins:0", "HTTPS://*.Example.COM:8443")]
    [InlineData("Cors:a:Credentials", "true")]
    [InlineData("Cors:a:Credentials", "false")]
    [InlineData("Cors:a:ExposedHeaders:0", "X-Total-Count")]
    [InlineData("Cors:a:ExposedHeaders:0", "x_custom-header~1")]
    public void Allowed_rule_change_is_not_refused(string key, string value)
    {
        Assert.Empty(Check((key, value)).Problems);
    }

    [Theory]
    [InlineData("https://admin:{0}@app.example.com")]
    [InlineData("admin:{0}@app.example.com")]
    public void An_origin_with_a_password_is_refused_without_printing_it(string origin)
    {
        const string password = "s3cr3t-pass";
        var result = Check(("Cors:a:Origins:0", string.Format(origin, password)));

        Assert.Equal(
            ["CORS rule 'a': an origin contains a user name or password. Remove it."],
            result.Problems);
        Assert.DoesNotContain(password, string.Join("\n", result.Problems));
    }

    [Fact]
    public void Two_mistakes_in_one_rule_are_both_listed()
    {
        var result = Check(
            ("Cors:a:Credentials", "yes"),
            ("Cors:a:ExposedHeaders:0", "X Total"));

        Assert.Equal(
            [
                "CORS rule 'a': Credentials is 'yes'. Use 'true' or 'false'.",
                "CORS rule 'a': 'X Total' is not a header name.",
            ],
            result.Problems);
    }

    [Fact]
    public void Two_routes_can_use_the_same_rule()
    {
        var result = Check(
            ("Routes:dev-other:ClusterId", "dev-orders-api"),
            ("Routes:dev-other:Match:Path", "/other/{**catch-all}"),
            ("Routes:dev-other:Metadata:Cors", "a"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void A_rule_name_in_another_case_is_the_same_rule()
    {
        Assert.Empty(Check(("Routes:dev-orders-api:Metadata:Cors", "A")).Problems);
    }

    [Theory]
    [InlineData("missing", "Route 'dev-other' uses the CORS rule 'missing', which doesn't exist.")]
    [InlineData("", "Route 'dev-other' uses the CORS rule '', which doesn't exist.")]
    public void Route_with_an_unknown_cors_rule_is_refused(string name, string expected)
    {
        var result = Check(
            ("Routes:dev-other:ClusterId", "dev-orders-api"),
            ("Routes:dev-other:Match:Path", "/other/{**catch-all}"),
            ("Routes:dev-other:Metadata:Cors", name));

        Assert.Equal([expected], result.Problems);
    }

    [Fact]
    public void Unused_rule_is_refused()
    {
        var result = Check(("Cors:b:Origins:0", "https://other.example.com"));

        Assert.Equal(
            ["CORS rule 'b' isn't used by any route. Add \"Cors\": \"b\" to the Metadata of a route, or remove the rule."],
            result.Problems);
    }
}
