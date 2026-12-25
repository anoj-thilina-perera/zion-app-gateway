using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class BackendAllowlistTests(EchoBackend backend) : IClassFixture<EchoBackend>
{
    private static BackendAllowlist Allowlist(string environment, params string[] entries)
    {
        var settings = new Dictionary<string, string?>();
        for (var i = 0; i < entries.Length; i++)
        {
            settings[$"Gateway:AllowedBackends:{i}"] = entries[i];
        }

        return BackendAllowlist.From(TokenCheckTests.Configuration(settings), new TokenCheckEnvironment(environment));
    }

    private static BackendAllowlist Listed(string environment) =>
        Allowlist(environment, "*.example.com", "shop-api", "10.1.0.0/16", "192.168.1.5");

    [Theory]
    [InlineData("https://shop-api-dev.example.com/")]
    [InlineData("https://x.azurewebsites.net/")]
    [InlineData("http://8.8.8.8/")]
    [InlineData("http://172.32.0.1/")]
    [InlineData("http://11.0.0.1/")]
    [InlineData("http://100.128.0.1/")]
    [InlineData("http://[2606:4700::1111]/")]
    public void Public_names_and_addresses_are_allowed_with_an_empty_list(string url)
    {
        Assert.Null(Allowlist("Production").Problem(new Uri(url)));
    }

    [Theory]
    [InlineData("http://localhost:5000/")]
    [InlineData("http://shop-api:8080/")]
    [InlineData("http://api.internal/")]
    [InlineData("http://x.local/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0x7f.1/")]
    [InlineData("http://10.1.2.3/")]
    [InlineData("http://172.31.255.255/")]
    [InlineData("http://192.168.1.1/")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::ffff:10.0.0.1]/")]
    [InlineData("http://[fd12::1]/")]
    public void Private_and_local_addresses_are_refused_with_an_empty_list_in_Production(string url)
    {
        var reason = Allowlist("Production").Problem(new Uri(url));

        Assert.NotNull(reason);
        Assert.Contains("add '", reason!);
    }

    [Theory]
    [InlineData("Production", "http://169.254.169.254/")]
    [InlineData("Production", "http://169.254.129.4:8081/")]
    [InlineData("Production", "http://168.63.129.16/")]
    [InlineData("Production", "http://[fe80::1]/")]
    [InlineData("Production", "http://[::ffff:169.254.169.254]/")]
    [InlineData("Production", "http://[64:ff9b::a9fe:a9fe]/")]
    [InlineData("Production", "http://2852039166/")]
    [InlineData("Development", "http://169.254.169.254/")]
    [InlineData("Development", "http://169.254.129.4:8081/")]
    [InlineData("Development", "http://168.63.129.16/")]
    [InlineData("Development", "http://[fe80::1]/")]
    [InlineData("Development", "http://[::ffff:169.254.169.254]/")]
    [InlineData("Development", "http://[64:ff9b::a9fe:a9fe]/")]
    [InlineData("Development", "http://2852039166/")]
    [InlineData("Test", "http://169.254.169.254/")]
    [InlineData("Test", "http://169.254.129.4:8081/")]
    [InlineData("Test", "http://168.63.129.16/")]
    [InlineData("Test", "http://[fe80::1]/")]
    [InlineData("Test", "http://[::ffff:169.254.169.254]/")]
    [InlineData("Test", "http://[64:ff9b::a9fe:a9fe]/")]
    [InlineData("Test", "http://2852039166/")]
    public void Never_addresses_are_refused_in_every_environment(string environment, string url)
    {
        foreach (var allowlist in new[]
        {
            Allowlist(environment),
            Allowlist(environment, "169.254.0.0/16", "*.example.com"),
        })
        {
            var reason = allowlist.Problem(new Uri(url));

            Assert.NotNull(reason);
            Assert.Contains("metadata", reason!);
        }
    }

    [Theory]
    [InlineData("http://169.254.169.254/")]
    [InlineData("http://[::ffff:169.254.169.254]/")]
    [InlineData("http://[64:ff9b::a9fe:a9fe]/")]
    [InlineData("http://2852039166/")]
    public void The_exact_listed_metadata_address_is_allowed(string url)
    {
        Assert.Null(Allowlist("Production", "169.254.169.254").Problem(new Uri(url)));
    }

    [Theory]
    [InlineData("http://169.254.129.4:8081/")]
    [InlineData("http://[fe80::1]/")]
    public void Other_metadata_addresses_stay_refused_when_only_one_is_listed(string url)
    {
        Assert.NotNull(Allowlist("Production", "169.254.169.254").Problem(new Uri(url)));
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    public void Development_and_Test_allow_local_addresses_with_an_empty_list(string environment)
    {
        var allowlist = Allowlist(environment);

        Assert.Null(allowlist.Problem(new Uri("http://localhost:5000/")));
        Assert.Null(allowlist.Problem(new Uri("http://10.1.2.3/")));
    }

    [Theory]
    [InlineData("https://a.example.com/")]
    [InlineData("https://A.B.Example.COM./")]
    [InlineData("http://shop-api:8080/")]
    [InlineData("http://10.1.200.3/")]
    [InlineData("http://192.168.1.5/")]
    public void Listed_names_ranges_and_addresses_are_allowed(string url)
    {
        Assert.Null(Listed("Production").Problem(new Uri(url)));
    }

    [Theory]
    [InlineData("Production", "https://example.com/")]
    [InlineData("Production", "https://badexample.com/")]
    [InlineData("Production", "https://example.com.evil.net/")]
    [InlineData("Production", "http://10.2.0.1/")]
    [InlineData("Production", "http://192.168.1.6/")]
    [InlineData("Production", "https://other.net/")]
    [InlineData("Development", "https://example.com/")]
    [InlineData("Development", "https://badexample.com/")]
    [InlineData("Development", "https://example.com.evil.net/")]
    [InlineData("Development", "http://10.2.0.1/")]
    [InlineData("Development", "http://192.168.1.6/")]
    [InlineData("Development", "https://other.net/")]
    public void Listed_entries_are_an_allowlist_in_every_environment(string environment, string url)
    {
        var reason = Listed(environment).Problem(new Uri(url));

        Assert.NotNull(reason);
        Assert.Contains("not in Gateway:AllowedBackends", reason!);
    }

    [Theory]
    [InlineData("https://x.example.com/")]
    [InlineData("x.example.com:443")]
    [InlineData("x.example.com/api")]
    [InlineData("*")]
    [InlineData("*.")]
    [InlineData("a b")]
    public void Bad_entries_throw_with_the_entry_in_the_message(string entry)
    {
        var settings = new Dictionary<string, string?> { ["Gateway:AllowedBackends:0"] = entry };

        var error = Assert.Throws<InvalidOperationException>(() =>
            BackendAllowlist.From(TokenCheckTests.Configuration(settings), new TokenCheckEnvironment("Production")));

        Assert.Contains(entry, error.Message);
        Assert.Contains("Leave out https://, ports and paths.", error.Message);
    }

    [Fact]
    public void A_cidr_entry_with_host_bits_is_read_as_its_network()
    {
        var allowlist = Allowlist("Production", "10.0.0.5/24");

        Assert.Null(allowlist.Problem(new Uri("http://10.0.0.77/")));
        var reason = allowlist.Problem(new Uri("http://10.0.1.1/"));

        Assert.NotNull(reason);
        Assert.Contains("not in Gateway:AllowedBackends", reason!);
    }

    [Fact]
    public void An_empty_list_in_json_is_an_empty_list()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"Gateway\":{\"AllowedBackends\":[]}}"));
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();

        var allowlist = BackendAllowlist.From(configuration, new TokenCheckEnvironment("Production"));

        Assert.Null(allowlist.Problem(new Uri("http://8.8.8.8/")));
        Assert.NotNull(allowlist.Problem(new Uri("http://10.1.2.3/")));
    }

    [Fact]
    public void A_single_value_instead_of_a_list_is_rejected()
    {
        var settings = new Dictionary<string, string?> { ["Gateway:AllowedBackends"] = "shop.example.com" };

        var error = Assert.Throws<InvalidOperationException>(() =>
            BackendAllowlist.From(TokenCheckTests.Configuration(settings), new TokenCheckEnvironment("Production")));

        Assert.Contains("Gateway__AllowedBackends__0", error.Message);
    }

    [Fact]
    public void AllowedAddresses_drops_private_addresses_for_a_public_name()
    {
        var kept = Allowlist("Production").AllowedAddresses(
            "shop.example.com",
            [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5")]);

        Assert.Equal(new[] { IPAddress.Parse("93.184.216.34") }, kept);
    }

    [Fact]
    public void AllowedAddresses_refuses_when_only_a_private_address_is_left()
    {
        var error = Assert.Throws<HttpRequestException>(() =>
            Allowlist("Production").AllowedAddresses("shop.example.com", [IPAddress.Parse("10.0.0.5")]));

        Assert.Contains("shop.example.com", error.Message);
        Assert.Contains("10.0.0.5", error.Message);
        Assert.Contains("add 'shop.example.com'", error.Message);
    }

    [Fact]
    public void A_listed_name_may_resolve_to_a_private_address_but_not_a_metadata_one()
    {
        var allowlist = Allowlist("Production", "shop.example.com");

        Assert.Equal(
            new[] { IPAddress.Parse("10.0.0.5") },
            allowlist.AllowedAddresses("shop.example.com", [IPAddress.Parse("10.0.0.5")]));

        var error = Assert.Throws<HttpRequestException>(() =>
            allowlist.AllowedAddresses("shop.example.com", [IPAddress.Parse("169.254.169.254")]));

        Assert.Contains("169.254.169.254", error.Message);
        Assert.Contains("link-local or cloud metadata", error.Message);

        var metadataAllowlist = Allowlist("Production", "shop.example.com", "169.254.169.254");

        Assert.Equal(
            new[] { IPAddress.Parse("169.254.169.254") },
            metadataAllowlist.AllowedAddresses("shop.example.com", [IPAddress.Parse("169.254.169.254")]));
    }

    [Fact]
    public async Task ConnectCallback_allows_localhost_in_Development_and_when_listed_but_not_in_Production()
    {
        var port = new Uri(backend.Address).Port;
        var url = $"http://localhost:{port}/";

        using (var handler = new SocketsHttpHandler { UseProxy = false, ConnectCallback = Allowlist("Development").ConnectAsync })
        using (var client = new HttpClient(handler))
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(url)).StatusCode);
        }

        using (var handler = new SocketsHttpHandler { UseProxy = false, ConnectCallback = Allowlist("Production").ConnectAsync })
        using (var client = new HttpClient(handler))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(url));
        }

        using (var handler = new SocketsHttpHandler { UseProxy = false, ConnectCallback = Allowlist("Production", "localhost").ConnectAsync })
        using (var client = new HttpClient(handler))
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(url)).StatusCode);
        }
    }
}
