using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway.Tests;

public class LogoTests
{
    [Theory]
    [InlineData("/gateway/admin")]
    [InlineData("/gateway/status")]
    public async Task The_gateways_own_pages_have_the_logo_and_load_it_from_nowhere(string path)
    {
        using var gateway = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.UseEnvironment("Development"));
        using var client = gateway.CreateClient();

        var page = await client.GetStringAsync(path);

        Assert.Contains($"href=\"{Logo.DataUri}\"", page);
        Assert.DoesNotContain("{{logo}}", page);
    }

    [Theory]
    [InlineData("", "No backends")]
    [InlineData("??", "0 of 2 backends healthy, 2 not used yet")]
    [InlineData("+?", "1 of 2 backends healthy, 1 not used yet")]
    [InlineData("++", "All 2 backends healthy", "ok")]
    [InlineData("+", "The backend is healthy", "ok")]
    [InlineData("+-?", "1 of 3 backends unhealthy", "bad")]
    public void The_status_page_sums_up_the_backends(string backends, string text, string css = "")
    {
        var health = backends.Select(c => c == '+' ? DestinationHealth.Healthy : c == '-' ? DestinationHealth.Unhealthy : DestinationHealth.Unknown).ToList();

        Assert.Equal((css, text), StatusPage.Overall(health));
    }
}
