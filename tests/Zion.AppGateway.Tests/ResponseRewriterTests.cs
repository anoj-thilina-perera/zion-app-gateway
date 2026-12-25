using Microsoft.AspNetCore.Http;
using Yarp.ReverseProxy.Configuration;
using Zion.AppGateway;

namespace Zion.AppGateway.Tests;

public sealed class ResponseRewriterTests
{
    [Theory]
    [InlineData("dev", "/dev/shop/api", "/dev/shop")]
    [InlineData("dev", "/dev/shop/v2/api", "/dev/shop/v2")]
    [InlineData("dev", "/dev/portal", "/dev/portal")]
    [InlineData("dev", "/shop/api", "/shop")]
    [InlineData(null, "/shop/api", "/shop")]
    [InlineData(null, "/portal", "/portal")]
    public void GetAppPath_returns_the_path_shared_by_an_apps_ui_and_api(
        string? environment, string prefix, string expected)
    {
        var metadata = environment is null
            ? null
            : new Dictionary<string, string> { [GatewayConfigFilter.EnvironmentKey] = environment };
        var route = new RouteConfig
        {
            RouteId = "r",
            Match = new RouteMatch { Path = prefix + RouteConventions.CatchAllSuffix },
            Metadata = metadata,
        };

        Assert.Equal(expected, RouteConventions.GetAppPath(route, prefix));
    }

    [Theory]
    [InlineData("/login", "/dev/shop/api/login")]
    [InlineData("/login?returnUrl=https://app.example.com/home", "/dev/shop/api/login?returnUrl=https://app.example.com/home")]
    [InlineData("/dev/shop/api?x=1", null)]
    [InlineData("/dev/shop/app/", null)]
    [InlineData("/dev/shopping", "/dev/shop/api/dev/shopping")]
    [InlineData("http://b1:5001/x?y=1#/home", "/dev/shop/api/x?y=1#/home")]
    [InlineData("http://b2:5002/signed-in", "/dev/shop/api/signed-in")]
    [InlineData("http://b1:5001/dev/shop/api/login", "/dev/shop/api/login")]
    [InlineData("https://gw.test/login", "/dev/shop/api/login")]
    [InlineData("https://GW.test:443/login", "/dev/shop/api/login")]
    [InlineData("https://gw.test:8443/login", null)]
    [InlineData("https://gw.test/dev/shop/app/", null)]
    [InlineData("https://gw.test/auth/realms/x", null)]
    [InlineData("https://accounts.example.com/login", null)]
    [InlineData("//evil.example/x", null)]
    [InlineData("login", null)]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void RewriteLocation_rewrites_as_specified(string? value, string? expected)
    {
        var rewriter = new ResponseRewriter(
            "/dev/shop/api",
            "/dev/shop",
            ["http://b1:5001/", "http://b2:5002/"]);

        var result = rewriter.RewriteLocation(
            value,
            new HostString("gw.test"),
            path => path.Equals("/auth", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/auth/", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("sid=1; Path=/; HttpOnly; SameSite=Lax", "sid=1; Path=/dev/shop; HttpOnly; SameSite=Lax")]
    [InlineData("sid=1; Path=/dev/shop/api; HttpOnly", "sid=1; Path=/dev/shop/api; HttpOnly")]
    [InlineData("app=1; Path=/app; Secure", "app=1; Path=/dev/shop/api/app; Secure")]
    [InlineData("__Host-sid=1; Path=/; Secure", "__Host-sid=1; Path=/; Secure")]
    [InlineData("sid=1; HttpOnly", "sid=1; HttpOnly")]
    [InlineData("sid=1; Path=/x; Path=/", "sid=1; Path=/dev/shop")]
    [InlineData("sid=1; path = /; HttpOnly", "sid=1; Path=/dev/shop; HttpOnly")]
    public void RewriteCookie_rewrites_as_specified(string cookie, string expected)
    {
        var rewriter = new ResponseRewriter("/dev/shop/api", "/dev/shop", []);

        Assert.Equal(expected, rewriter.RewriteCookie(cookie));
    }
}
