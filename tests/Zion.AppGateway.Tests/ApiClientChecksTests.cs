using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class ApiClientChecksTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private const string ValidHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string UpperHash = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private const string OtherHash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private readonly IConfigValidator _validator = factory.Services.GetRequiredService<IConfigValidator>();

    private static Dictionary<string, string?> Base() => new()
    {
        ["ReverseProxy:Routes:dev-orders-api:ClusterId"] = "dev-orders-api",
        ["ReverseProxy:Routes:dev-orders-api:Match:Path"] = "/orders/{**catch-all}",
        ["ReverseProxy:Routes:dev-orders-api:Metadata:Environment"] = "dev",
        ["ReverseProxy:Routes:dev-orders-api:Metadata:RequireApiKey"] = "true",
        ["ReverseProxy:Routes:dev-plain:ClusterId"] = "dev-plain",
        ["ReverseProxy:Routes:dev-plain:Match:Path"] = "/plain/{**catch-all}",
        ["ReverseProxy:Routes:dev-plain:Metadata:Environment"] = "dev",
        ["ReverseProxy:Clusters:dev-orders-api:Destinations:d1:Address"] = "https://orders-dev.example.com/",
        ["ReverseProxy:Clusters:dev-plain:Destinations:d1:Address"] = "https://plain-dev.example.com/",
        ["Clients:a:Environment"] = "dev",
        ["Clients:a:Keys:0"] = ValidHash,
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
        return ApiClientChecks.Problems(configuration.GetSection("Clients:a")).ToList();
    }

    [Theory]
    [InlineData("Clients:a:Bogus", "x", "Client 'a' has an unknown setting 'Bogus'. Known settings: Environment, Routes, Keys, RequestsPerMinute, RequestsPerDay.")]
    [InlineData("Clients:a:Environment", "dev shop", "Client 'a': Environment is 'dev shop'. Use one word, such as 'dev'.")]
    [InlineData("Clients:a:Keys:0", null, "Client 'a' has no Keys. Create one with 'dotnet run --project src/Zion.AppGateway -- new-key' and add its hash.")]
    [InlineData("Clients:a:Keys:0", "abc", "Client 'a': Keys:0 is not a hash. Add the hash that 'new-key' prints, never the key itself.")]
    [InlineData("Clients:a:Keys:1", "abc", "Client 'a': Keys:1 is not a hash. Add the hash that 'new-key' prints, never the key itself.")]
    [InlineData("Clients:a:Keys:1", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg", "Client 'a': Keys:1 is not a hash. Add the hash that 'new-key' prints, never the key itself.")]
    [InlineData("Clients:a:Keys:1", ValidHash, "Client 'a' has the same key twice.")]
    [InlineData("Clients:a:Keys:1", UpperHash, "Client 'a' has the same key twice.")]
    [InlineData("Clients:a:RequestsPerMinute", "0", "Client 'a': RequestsPerMinute is '0'. Use a whole number above 0, or remove it for no limit.")]
    [InlineData("Clients:a:RequestsPerMinute", "-1", "Client 'a': RequestsPerMinute is '-1'. Use a whole number above 0, or remove it for no limit.")]
    [InlineData("Clients:a:RequestsPerMinute", "+1", "Client 'a': RequestsPerMinute is '+1'. Use a whole number above 0, or remove it for no limit.")]
    [InlineData("Clients:a:RequestsPerMinute", "1,000", "Client 'a': RequestsPerMinute is '1,000'. Use a whole number above 0, or remove it for no limit.")]
    [InlineData("Clients:a:RequestsPerMinute", "1000000001", "Client 'a': RequestsPerMinute is '1000000001'. Use a whole number above 0, or remove it for no limit.")]
    [InlineData("Clients:a:RequestsPerMinute", "many", "Client 'a': RequestsPerMinute is 'many'. Use a whole number above 0, or remove it for no limit.")]
    [InlineData("Clients:a:RequestsPerDay", "0", "Client 'a': RequestsPerDay is '0'. Use a whole number above 0, or remove it for no limit.")]
    [InlineData("Clients:a:RequestsPerDay", "1000000001", "Client 'a': RequestsPerDay is '1000000001'. Use a whole number above 0, or remove it for no limit.")]
    [InlineData("Clients:a:Routes:0", "nope", "Client 'a' names the route 'nope', which doesn't exist.")]
    [InlineData("Clients:a:Routes:0", "dev-plain", "Client 'a' names the route 'dev-plain', which doesn't need a key. Add \"RequireApiKey\": \"true\" to it, or remove it here.")]
    [InlineData("Clients:a:Environment", "dvv", "Client 'a' is for dvv, but no route with RequireApiKey is.")]
    public void Bad_client_setting_is_refused_with_one_clear_message(string key, string? value, string expected)
    {
        var result = Check((key, value));

        Assert.Equal([expected], result.Problems);
    }

    [Theory]
    [InlineData("Clients:a:RequestsPerMinute", "60")]
    [InlineData("Clients:a:RequestsPerMinute", "1")]
    [InlineData("Clients:a:RequestsPerMinute", "1000000000")]
    [InlineData("Clients:a:RequestsPerDay", "10000")]
    [InlineData("Clients:a:RequestsPerDay", "1")]
    [InlineData("Clients:a:RequestsPerDay", "1000000000")]
    [InlineData("Clients:a:Keys:1", OtherHash)]
    [InlineData("Clients:a:Keys:0", UpperHash)]
    [InlineData("Clients:a:Routes:0", "dev-orders-api")]
    [InlineData("Clients:a:Routes:0", "DEV-ORDERS-API")]
    [InlineData("Clients:a:Environment", "dev")]
    public void Allowed_client_change_is_not_refused(string key, string value)
    {
        Assert.Empty(Check((key, value)).Problems);
    }

    [Fact]
    public void Client_without_limits_and_environment_is_fine()
    {
        Assert.Empty(Check(("Clients:a:Environment", null)).Problems);
    }

    [Fact]
    public void Client_for_dev_with_a_dev_route_is_fine()
    {
        var result = Check(
            ("Clients:a:Environment", "dev"),
            ("Clients:a:Routes:0", "dev-orders-api"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Client_of_another_environment_than_its_route_is_refused()
    {
        var result = Check(
            ("Routes:qa-orders:ClusterId", "qa-orders"),
            ("Routes:qa-orders:Match:Path", "/qa-orders/{**catch-all}"),
            ("Routes:qa-orders:Metadata:Environment", "qa"),
            ("Routes:qa-orders:Metadata:RequireApiKey", "true"),
            ("Clusters:qa-orders:Destinations:d1:Address", "https://orders-qa.example.com/"),
            ("Clients:a:Environment", "dev"),
            ("Clients:a:Routes:0", "qa-orders"));

        Assert.Equal(["Client 'a' is for dev, but route 'qa-orders' isn't."], result.Problems);
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("dev/mobile")]
    [InlineData("dev@mobile")]
    public void Bad_client_name_is_refused(string name)
    {
        var result = Check(($"Clients:{name}:Keys:0", ValidHash));

        Assert.Equal([$"Client '{name}': use only letters, digits, '.', '_' and '-' in the name, at most 64."], result.Problems);
    }

    [Fact]
    public void Too_long_client_name_is_refused()
    {
        var name = new string('a', 65);
        var result = Check(($"Clients:{name}:Keys:0", ValidHash));

        Assert.Equal([$"Client '{name}': use only letters, digits, '.', '_' and '-' in the name, at most 64."], result.Problems);
    }

    [Theory]
    [InlineData(63)]
    [InlineData(65)]
    public void Key_hash_of_the_wrong_length_is_refused(int length)
    {
        var result = Check(("Clients:a:Keys:0", new string('a', length)));

        Assert.Equal(
            ["Client 'a': Keys:0 is not a hash. Add the hash that 'new-key' prints, never the key itself."],
            result.Problems);
    }

    [Fact]
    public void Keys_as_a_single_text_is_refused_without_the_value()
    {
        var key = ApiKey.Create();

        var problems = JsonProblems($"{{\"Clients\":{{\"a\":{{\"Keys\":\"{key}\"}}}}}}");

        Assert.Equal(["Client 'a': Keys must be a list, such as [ \"...\" ]."], problems);
        Assert.DoesNotContain(key, string.Join("\n", problems));
    }

    [Fact]
    public void Routes_as_a_single_text_is_refused_without_the_value()
    {
        var problems = JsonProblems(
            $"{{\"Clients\":{{\"a\":{{\"Keys\":[\"{ValidHash}\"],\"Routes\":\"dev-orders-api\"}}}}}}");

        Assert.Equal(["Client 'a': Routes must be a list, such as [ \"...\" ]."], problems);
    }

    [Fact]
    public void Empty_keys_list_from_json_is_refused()
    {
        var problems = JsonProblems("{\"Clients\":{\"a\":{\"Keys\":[]}}}");

        Assert.Equal(
            ["Client 'a' has no Keys. Create one with 'dotnet run --project src/Zion.AppGateway -- new-key' and add its hash."],
            problems);
    }

    [Fact]
    public void Empty_routes_list_from_json_is_refused()
    {
        var problems = JsonProblems(
            $"{{\"Clients\":{{\"a\":{{\"Keys\":[\"{ValidHash}\"],\"Routes\":[]}}}}}}");

        Assert.Equal(
            ["Client 'a': Routes is empty, so it would allow every route. Remove it or name the routes."],
            problems);
    }

    [Fact]
    public void Client_for_an_environment_where_no_route_needs_a_key_is_refused()
    {
        var result = Check(
            ("Routes:qa-plain:ClusterId", "dev-plain"),
            ("Routes:qa-plain:Match:Path", "/plain/{**catch-all}"),
            ("Routes:qa-plain:Metadata:Environment", "qa"),
            ("Clients:a:Environment", "qa"));

        Assert.Equal(["Client 'a' is for qa, but no route with RequireApiKey is."], result.Problems);
    }

    [Fact]
    public void Two_clients_with_the_same_key_are_refused()
    {
        var result = Check(("Clients:b:Keys:0", UpperHash));

        Assert.Equal(["Clients 'a' and 'b' have the same key. Give each its own."], result.Problems);
    }

    [Fact]
    public void A_key_in_Keys_is_not_printed()
    {
        var key = ApiKey.Create();

        var result = Check(("Clients:a:Keys:0", key));

        Assert.Equal(
            ["Client 'a': Keys:0 is not a hash. Add the hash that 'new-key' prints, never the key itself."],
            result.Problems);
        Assert.DoesNotContain(key, string.Join("\n", result.Problems));
    }

    [Fact]
    public void Two_mistakes_in_one_client_are_both_listed()
    {
        var result = Check(
            ("Clients:a:Environment", "dev shop"),
            ("Clients:a:RequestsPerMinute", "0"));

        Assert.Equal(
            [
                "Client 'a': Environment is 'dev shop'. Use one word, such as 'dev'.",
                "Client 'a': RequestsPerMinute is '0'. Use a whole number above 0, or remove it for no limit.",
            ],
            result.Problems);
    }
}
