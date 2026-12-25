using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class RedirectChecksTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly IConfigValidator _validator = factory.Services.GetRequiredService<IConfigValidator>();

    private static Dictionary<string, string?> RedirectBase() => new()
    {
        ["Redirects:x:Path"] = "/old/{**catch-all}",
        ["Redirects:x:Target"] = "https://docs.example.com/",
        ["Gateway:AllowedRedirectHosts:0"] = "docs.example.com",
    };

    private static IReadOnlyList<string> RedirectProblems(params (string Key, string? Value)[] changes)
    {
        var settings = RedirectBase();
        foreach (var (key, value) in changes)
        {
            if (value is null)
            {
                settings.Remove(key);
            }
            else
            {
                settings[key] = value;
            }
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return RedirectChecks.From(configuration).Problems(configuration.GetSection("Redirects:x")).ToList();
    }

    private static Dictionary<string, string?> Base() => new()
    {
        ["ReverseProxy:Routes:dev-shop-api:ClusterId"] = "dev-shop-api",
        ["ReverseProxy:Routes:dev-shop-api:Match:Path"] = "/shop/api/{**catch-all}",
        ["ReverseProxy:Routes:dev-shop-api:Metadata:Environment"] = "dev",
        ["ReverseProxy:Routes:dev-shop-app:ClusterId"] = "dev-shop-app",
        ["ReverseProxy:Routes:dev-shop-app:Match:Path"] = "/shop/app/{**catch-all}",
        ["ReverseProxy:Routes:dev-shop-app:Metadata:Environment"] = "dev",
        ["ReverseProxy:Clusters:dev-shop-api:Destinations:d1:Address"] = "https://shop-api-dev.example.com/",
        ["ReverseProxy:Clusters:dev-shop-app:Destinations:d1:Address"] = "https://shop-app-dev.example.com/",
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

            var fullKey = key.StartsWith("Gateway:", StringComparison.Ordinal) || key.StartsWith("Redirects:", StringComparison.Ordinal)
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

    [Theory]
    [InlineData("Redirects:x:Pth", "x", "Redirect 'x' has an unknown setting 'Pth'. Known settings: Environment, Path, Target, Status, KeepQuery.")]
    [InlineData("Redirects:x:Path", "", "Redirect 'x' has no Path.")]
    [InlineData("Redirects:x:Path", null, "Redirect 'x' has no Path.")]
    [InlineData("Redirects:x:Target", "", "Redirect 'x' has no Target.")]
    [InlineData("Redirects:x:Path", "old", "Redirect 'x': the path 'old' must start with '/'.")]
    [InlineData("Redirects:x:Path", "/old?x", "Redirect 'x': the path '/old?x' must not contain '?' or '#'.")]
    [InlineData("Redirects:x:Path", "/old#x", "Redirect 'x': the path '/old#x' must not contain '?' or '#'.")]
    [InlineData("Redirects:x:Path", "/old/{id}", "Redirect 'x': the path '/old/{id}' can only have '{**catch-all}', and only at the end, after a '/'.")]
    [InlineData("Redirects:x:Path", "/old/*", "Redirect 'x': the path '/old/*' can only have '{**catch-all}', and only at the end, after a '/'.")]
    [InlineData("Redirects:x:Environment", "dev shop", "Redirect 'x': Environment is 'dev shop'. Use one word, such as 'dev'.")]
    [InlineData("Redirects:x:Status", "303", "Redirect 'x': Status is '303'. Use 301, 302, 307 or 308.")]
    [InlineData("Redirects:x:KeepQuery", "yes", "Redirect 'x': KeepQuery is 'yes'. Use 'true' or 'false'.")]
    [InlineData("Redirects:x:Target", "https://docs.example.com/a b", "Redirect 'x': the target has a space or another character that a web address can't have. Write it encoded, such as %20.")]
    [InlineData("Redirects:x:Target", "https://docs.example.com/a\\b", "Redirect 'x': the target has a space or another character that a web address can't have. Write it encoded, such as %20.")]
    [InlineData("Redirects:x:Target", "//x.com", "Redirect 'x': the target '//x.com' is not a path such as '/shop/app/' or a full address such as 'https://www.example.com/'.")]
    [InlineData("Redirects:x:Target", "docs.example.com/", "Redirect 'x': the target 'docs.example.com/' is not a path such as '/shop/app/' or a full address such as 'https://www.example.com/'.")]
    [InlineData("Redirects:x:Target", "https://admin:secret@docs.example.com/", "Redirect 'x': the target contains a user name or password. Remove it.")]
    [InlineData("Redirects:x:Target", "https://docs.example.com/{id}", "Redirect 'x': the target 'https://docs.example.com/{id}' can only have '{**catch-all}', and only at the end of its path, after a '/'.")]
    [InlineData("Redirects:x:Target", "https://docs.example.com/{**catch-all}/x", "Redirect 'x': the target 'https://docs.example.com/{**catch-all}/x' can only have '{**catch-all}', and only at the end of its path, after a '/'.")]
    [InlineData("Redirects:x:Target", "https://docs.example.com/x?u={**catch-all}", "Redirect 'x': the target 'https://docs.example.com/x?u={**catch-all}' can only have '{**catch-all}', and only at the end of its path, after a '/'.")]
    [InlineData("Redirects:x:Target", "https://docs.example.com/x#{**catch-all}", "Redirect 'x': the target 'https://docs.example.com/x#{**catch-all}' can only have '{**catch-all}', and only at the end of its path, after a '/'.")]
    [InlineData("Redirects:x:Target", "https://docs.example.net/", "Redirect 'x': 'docs.example.net' is not in Gateway:AllowedRedirectHosts.")]
    public void Bad_redirect_is_refused_with_one_clear_message(string key, string? value, string expected)
    {
        var problems = RedirectProblems((key, value));

        Assert.Equal([expected], problems);
    }

    [Fact]
    public void Target_with_a_catch_all_needs_a_catch_all_in_the_path()
    {
        var problems = RedirectProblems(
            ("Redirects:x:Path", "/old"),
            ("Redirects:x:Target", "https://docs.example.com/{**catch-all}"));

        Assert.Equal(["Redirect 'x': the target has '{**catch-all}', but the path doesn't."], problems);
    }

    [Theory]
    [InlineData("Redirects:x:Status", "301")]
    [InlineData("Redirects:x:Status", "302")]
    [InlineData("Redirects:x:Status", "307")]
    [InlineData("Redirects:x:Status", "308")]
    [InlineData("Redirects:x:KeepQuery", "false")]
    [InlineData("Redirects:x:KeepQuery", "true")]
    [InlineData("Redirects:x:Target", "/shop/app/")]
    [InlineData("Redirects:x:Target", "https://docs.example.com/old?a=1#frag")]
    [InlineData("Redirects:x:Target", "https://docs.example.com/{**catch-all}?a=1")]
    [InlineData("Redirects:x:Path", "/")]
    [InlineData("Redirects:x:Path", "/{**catch-all}")]
    [InlineData("Redirects:x:Path", "/old")]
    [InlineData("Gateway:AllowedRedirectHosts:0", "Docs.Example.COM")]
    [InlineData("Gateway:AllowedRedirectHosts:0", "*.example.com")]
    public void Allowed_redirect_change_is_not_refused(string key, string value)
    {
        Assert.Empty(RedirectProblems((key, value)));
    }

    [Fact]
    public void Ip_address_entry_allows_that_host()
    {
        var problems = RedirectProblems(
            ("Gateway:AllowedRedirectHosts:0", "127.0.0.1"),
            ("Redirects:x:Target", "http://127.0.0.1/old"));

        Assert.Empty(problems);
    }

    [Fact]
    public void Wildcard_does_not_allow_the_domain_itself()
    {
        var problems = RedirectProblems(
            ("Gateway:AllowedRedirectHosts:0", "*.example.com"),
            ("Redirects:x:Target", "https://example.com/"));

        Assert.Equal(["Redirect 'x': 'example.com' is not in Gateway:AllowedRedirectHosts."], problems);
    }

    [Fact]
    public void Without_allowed_hosts_other_sites_are_refused()
    {
        var problems = RedirectProblems(("Gateway:AllowedRedirectHosts:0", null));

        Assert.Equal(["Redirect 'x': 'docs.example.com' is not in Gateway:AllowedRedirectHosts."], problems);
    }

    [Fact]
    public void Without_allowed_hosts_paths_are_fine()
    {
        var problems = RedirectProblems(
            ("Gateway:AllowedRedirectHosts:0", null),
            ("Redirects:x:Target", "/shop/app/"));

        Assert.Empty(problems);
    }

    [Fact]
    public void Empty_allowed_hosts_list_from_json_is_fine()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"Gateway\":{\"AllowedRedirectHosts\":[]},\"Redirects\":{\"x\":{\"Path\":\"/old\",\"Target\":\"https://docs.example.com/\"}}}"));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();

        var problems = RedirectChecks.From(configuration).Problems(configuration.GetSection("Redirects:x")).ToList();

        Assert.Equal(["Redirect 'x': 'docs.example.com' is not in Gateway:AllowedRedirectHosts."], problems);
    }

    [Theory]
    [InlineData("https://admin:secret@docs.example.com/")]
    [InlineData("https://admin:secret@docs.example.com/{id}")]
    [InlineData("ftp://admin:secret@docs.example.com/")]
    [InlineData("//admin:secret@docs.example.com/")]
    [InlineData("https://admin:secret@docs.example.com/a b")]
    public void A_password_in_a_target_is_not_printed(string target)
    {
        var problems = RedirectProblems(("Redirects:x:Target", target));

        Assert.DoesNotContain("secret", Assert.Single(problems));
    }

    [Fact]
    public void Two_mistakes_in_one_rule_are_both_listed()
    {
        var problems = RedirectProblems(
            ("Redirects:x:Status", "303"),
            ("Redirects:x:KeepQuery", "yes"));

        Assert.Equal(
            [
                "Redirect 'x': Status is '303'. Use 301, 302, 307 or 308.",
                "Redirect 'x': KeepQuery is 'yes'. Use 'true' or 'false'.",
            ],
            problems);
    }

    [Theory]
    [InlineData("https://x.example.com")]
    [InlineData("x.example.com/a")]
    [InlineData("x.example.com:443")]
    [InlineData("*")]
    [InlineData("*.")]
    [InlineData("a b")]
    public void Wrong_allowed_host_entry_is_refused(string entry)
    {
        var settings = RedirectBase();
        settings["Gateway:AllowedRedirectHosts:0"] = entry;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var error = Assert.Throws<InvalidOperationException>(() => RedirectChecks.From(configuration));

        Assert.Contains("Gateway:AllowedRedirectHosts", error.Message);
        Assert.Contains(entry, error.Message);
    }

    [Fact]
    public void Allowed_hosts_written_as_one_text_are_refused()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Gateway:AllowedRedirectHosts"] = "docs.example.com" })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() => RedirectChecks.From(configuration));

        Assert.Contains("must be a list", error.Message);
    }

    [Fact]
    public void A_route_with_a_broken_path_is_reported_next_to_a_redirect()
    {
        var result = Check(
            ("Routes:dev-shop-api:Match:Path", "/shop/{a}{b}"),
            ("Redirects:x:Path", "/old"),
            ("Redirects:x:Target", "/shop/app/"));

        Assert.Contains("'dev-shop-api'", Assert.Single(result.Problems));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("dev.example.com", "qa.example.com")]
    public void Same_path_in_dev_and_qa_is_fine(string? devHost, string? qaHost)
    {
        var result = Check(
            ("Gateway:Hosts:dev", devHost),
            ("Gateway:Hosts:qa", qaHost),
            ("Redirects:dev-old:Environment", "dev"),
            ("Redirects:dev-old:Path", "/old"),
            ("Redirects:dev-old:Target", "/shop/app/"),
            ("Redirects:qa-old:Environment", "qa"),
            ("Redirects:qa-old:Path", "/old"),
            ("Redirects:qa-old:Target", "/shop/app/"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Redirect_and_route_with_the_same_path_are_refused()
    {
        var result = Check(
            ("Redirects:x:Environment", "dev"),
            ("Redirects:x:Path", "/shop/api/{**catch-all}"),
            ("Redirects:x:Target", "/shop/app/"));

        Assert.Equal(
            ["Redirect 'x' and route 'dev-shop-api' both match /dev/shop/api/{**catch-all}. Change the path of one of them."],
            result.Problems);
    }

    [Fact]
    public void Two_redirects_with_the_same_path_are_refused()
    {
        var result = Check(
            ("Redirects:a:Environment", "dev"),
            ("Redirects:a:Path", "/old"),
            ("Redirects:a:Target", "/shop/app/"),
            ("Redirects:b:Environment", "dev"),
            ("Redirects:b:Path", "/old"),
            ("Redirects:b:Target", "/shop/app/"));

        Assert.Equal(
            ["Redirects 'a' and 'b' both match /dev/old. Change the path of one of them."],
            result.Problems);
    }

    [Fact]
    public void Redirect_to_a_reserved_path_is_refused()
    {
        var result = Check(
            ("Redirects:x:Path", "/gateway/x"),
            ("Redirects:x:Target", "/shop/app/"));

        Assert.Equal(
            ["Redirect 'x': '/gateway/x' belongs to the gateway itself. Use another path."],
            result.Problems);
    }

    [Fact]
    public void Redirect_to_itself_is_refused()
    {
        var result = Check(
            ("Redirects:x:Path", "/old/{**catch-all}"),
            ("Redirects:x:Target", "/old/{**catch-all}"));

        Assert.Equal(["Redirect 'x' leads back to itself."], result.Problems);
    }

    [Fact]
    public void Redirect_with_and_without_a_last_slash_is_refused()
    {
        var result = Check(
            ("Redirects:x:Path", "/shop/app"),
            ("Redirects:x:Target", "/shop/app/"));

        Assert.Equal(["Redirect 'x' leads back to itself."], result.Problems);
    }

    [Fact]
    public void Two_redirects_that_lead_to_each_other_are_refused()
    {
        var result = Check(
            ("Redirects:a:Path", "/a"),
            ("Redirects:a:Target", "/b"),
            ("Redirects:b:Path", "/b"),
            ("Redirects:b:Target", "/a"));

        Assert.Equal(
            [
                "Redirect 'a' leads back to itself.",
                "Redirect 'b' leads back to itself.",
            ],
            result.Problems);
    }

    [Fact]
    public void A_catch_all_redirect_under_itself_is_refused()
    {
        var result = Check(
            ("Redirects:x:Path", "/old/{**catch-all}"),
            ("Redirects:x:Target", "/old/new/{**catch-all}"));

        Assert.Equal(["Redirect 'x' leads back to itself."], result.Problems);
    }

    [Theory]
    [InlineData("/old/a%20b", "/old/a b/{**catch-all}", true)]
    [InlineData("/OLD/x?a=1#top", "/old/x", true)]
    [InlineData("/old/7", "/other", false)]
    public void Loops_are_found_like_requests_are_matched(string target, string otherPath, bool loops)
    {
        // "/old/{id}" is more exact than the catch-all, so without a rule for it the route answers.
        var result = Check(
            ("Routes:item:ClusterId", "dev-shop-api"),
            ("Routes:item:Match:Path", "/old/{id}"),
            ("Redirects:x:Path", "/old/{**catch-all}"),
            ("Redirects:x:Target", target),
            ("Redirects:y:Path", otherPath),
            ("Redirects:y:Target", "/old/one/two"));

        Assert.Equal(
            loops ? ["Redirect 'x' leads back to itself."] : [],
            result.Problems.Where(problem => problem.StartsWith("Redirect 'x'", StringComparison.Ordinal)));
    }

    [Fact]
    public void Redirects_of_another_host_are_not_a_loop()
    {
        var result = Check(
            ("Gateway:Hosts:dev", "dev.example.com"),
            ("Gateway:Hosts:qa", "qa.example.com"),
            ("Redirects:dev-a:Environment", "dev"),
            ("Redirects:dev-a:Path", "/a"),
            ("Redirects:dev-a:Target", "/b"),
            ("Redirects:qa-b:Environment", "qa"),
            ("Redirects:qa-b:Path", "/b"),
            ("Redirects:qa-b:Target", "/a"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Redirects_on_the_same_host_can_be_a_loop()
    {
        var result = Check(
            ("Gateway:Hosts:dev", "dev.example.com"),
            ("Redirects:a:Environment", "dev"),
            ("Redirects:a:Path", "/a"),
            ("Redirects:a:Target", "/b"),
            ("Redirects:b:Environment", "dev"),
            ("Redirects:b:Path", "/b"),
            ("Redirects:b:Target", "/a"));

        Assert.Equal(["Redirect 'a' leads back to itself.", "Redirect 'b' leads back to itself."], result.Problems);
    }

    [Fact]
    public void A_catch_all_redirect_above_a_route_is_fine()
    {
        var result = Check(
            ("Redirects:x:Environment", "dev"),
            ("Redirects:x:Path", "/shop/{**catch-all}"),
            ("Redirects:x:Target", "/shop/app/"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void A_root_catch_all_redirect_above_a_route_is_fine()
    {
        var result = Check(
            ("Redirects:x:Environment", "dev"),
            ("Redirects:x:Path", "/{**catch-all}"),
            ("Redirects:x:Target", "/shop/app/"));

        Assert.Empty(result.Problems);
    }
}
