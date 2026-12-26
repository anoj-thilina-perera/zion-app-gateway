using System.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Zion.AppGateway.Tests;

public sealed class ConfigChecksTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private const string ValidHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly IConfigValidator _validator = factory.Services.GetRequiredService<IConfigValidator>();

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

    private CheckedConfig Check(params (string? Key, string? Value)[] changes) => Check([], changes);

    private CheckedConfig Check(IReadOnlyList<RouteConfig> inUse, params (string? Key, string? Value)[] changes)
    {
        var settings = Base();
        foreach (var (key, value) in changes)
        {
            if (key is null)
            {
                continue;
            }

            var fullKey = key.StartsWith("Gateway:", StringComparison.Ordinal)
                || key.StartsWith("Clients:", StringComparison.Ordinal)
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

        return CheckSettings(settings, inUse);
    }

    private CheckedConfig CheckSettings(Dictionary<string, string?> settings, IReadOnlyList<RouteConfig>? inUse = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var checks = new ConfigChecks(
            _validator,
            [new GatewayConfigFilter(configuration)],
            BackendAllowlist.From(configuration, new TokenCheckEnvironment("Production")),
            RedirectChecks.From(configuration));
        return checks.Read(configuration, inUse ?? []);
    }

    [Fact]
    public void Valid_base_has_no_problems_and_keeps_the_raw_path()
    {
        var result = Check();

        Assert.Empty(result.Problems);
        Assert.Equal("/shop/api/{**catch-all}", result.Routes.Single(r => r.RouteId == "dev-shop-api").Match.Path);
    }

    [Theory]
    [InlineData("Gateway:Hosts:qa", "https://dev.example.com/app", "Gateway:Hosts:qa is 'https://dev.example.com/app'. Use only the host name, without https:// or a path.")]
    [InlineData("Routes:dev-shop-api:Bogus", "x", "Route 'dev-shop-api' has an unknown setting 'Bogus'.")]
    [InlineData("Routes:dev-shop-api:Match:Bogus", "x", "Route 'dev-shop-api' has an unknown setting 'Match:Bogus'.")]
    [InlineData("Clusters:dev-shop-api:Bogus", "x", "Cluster 'dev-shop-api' has an unknown setting 'Bogus'.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Bogus", "x", "Cluster 'dev-shop-api' has an unknown setting 'Destinations:d1:Bogus'.")]
    [InlineData("Clusters:dev-shop-api:HealthCheck:Passiv", "x", "Cluster 'dev-shop-api' has an unknown setting 'HealthCheck:Passiv'.")]
    [InlineData("Clusters:dev-shop-api:HttpRequest:ActivityTimout", "x", "Cluster 'dev-shop-api' has an unknown setting 'HttpRequest:ActivityTimout'.")]
    [InlineData("Routes:dev-shop-api:Match:Headers:0:Nam", "x", "Route 'dev-shop-api' has an unknown setting 'Match:Headers:0:Nam'.")]
    [InlineData("Routes:dev-shop-api:Match:Methods", "GET", "Route 'dev-shop-api' has the text 'GET' in 'Match:Methods', but a list or an object belongs there.")]
    [InlineData("Routes:dev-shop-api:Transforms", "x", "Route 'dev-shop-api' has the text 'x' in 'Transforms', but a list or an object belongs there.")]
    [InlineData("Clusters:dev-shop-api:HttpRequest", "00:00:15", "Cluster 'dev-shop-api' has the text '00:00:15' in 'HttpRequest', but a list or an object belongs there.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Adress", "x", "Cluster 'dev-shop-api' has an unknown setting 'Destinations:d1:Adress'.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Address", "", "Cluster 'dev-shop-api', backend 'd1': the address is missing.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Address", "https://user:***@shop-api-dev.example.com/", "Cluster 'dev-shop-api', backend 'd1': the address contains a user name or password. Remove it.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Address", "shop-api-dev.example.com/", "Cluster 'dev-shop-api', backend 'd1': 'shop-api-dev.example.com/' is not a web address. Start it with https:// or http://.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Address", "https://shop-api-dev.example.com/?x=1", "Cluster 'dev-shop-api', backend 'd1': 'https://shop-api-dev.example.com/?x=1' must not contain '?' or '#'.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Address", "https://shop-api-dev.example.com/#frag", "Cluster 'dev-shop-api', backend 'd1': 'https://shop-api-dev.example.com/#frag' must not contain '?' or '#'.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Address", "https://169.254.169.254/", "Cluster 'dev-shop-api', backend 'd1': 169.254.169.254 is a link-local or cloud metadata address, which can hand out the gateway's own credentials.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Health", "shop-api-dev.example.com/health", "Cluster 'dev-shop-api', backend 'd1' (Health): 'shop-api-dev.example.com/health' is not a web address. Start it with https:// or http://.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Health", "https://user:***@health.example.com/", "Cluster 'dev-shop-api', backend 'd1' (Health): the address contains a user name or password. Remove it.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Health", "", "Cluster 'dev-shop-api', backend 'd1' (Health): the address is missing.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Health", "https://health.example.com/?x=1", "Cluster 'dev-shop-api', backend 'd1' (Health): 'https://health.example.com/?x=1' must not contain '?' or '#'.")]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Health", "https://169.254.169.254/", "Cluster 'dev-shop-api', backend 'd1' (Health): 169.254.169.254 is a link-local or cloud metadata address, which can hand out the gateway's own credentials.")]
    [InlineData("Clusters:dev-shop-api:HttpClient:WebProxy:Address", "http://user:***@proxy.example.com/", "Cluster 'dev-shop-api' (WebProxy): the address contains a user name or password. Remove it.")]
    [InlineData("Clusters:dev-shop-api:HttpClient:WebProxy:Address", "https://proxy.example.com/?x=1", "Cluster 'dev-shop-api' (WebProxy): 'https://proxy.example.com/?x=1' must not contain '?' or '#'.")]
    [InlineData("Clusters:dev-shop-api:HttpClient:WebProxy:Address", "https://169.254.169.254/", "Cluster 'dev-shop-api' (WebProxy): 169.254.169.254 is a link-local or cloud metadata address, which can hand out the gateway's own credentials.")]
    [InlineData("Routes:dev-shop-api:ClusterId", null, "Route 'dev-shop-api' has no ClusterId.")]
    [InlineData("Routes:dev-shop-api:ClusterId", "dev-shop-other", "Route 'dev-shop-api' uses cluster 'dev-shop-other', which doesn't exist.")]
    [InlineData("Routes:dev-shop-api:Match:Path", "shop/api/{**catch-all}", "Route 'dev-shop-api': the path 'shop/api/{**catch-all}' must start with '/'.")]
    [InlineData("Routes:dev-shop-api:Match:Path", "/shop/api/*", "Route 'dev-shop-api': '*' in '/shop/api/*' is not a wildcard here. End the path with '/{**catch-all}'.")]
    [InlineData("Routes:dev-shop-api:Match:Path", "/shop/api/{**rest}", "Route 'dev-shop-api': end the path '/shop/api/{**rest}' with '/{**catch-all}'. With another name the gateway doesn't strip the prefix.")]
    [InlineData("Routes:dev-shop-api:Match:Hosts:0", "https://shop-api-dev.example.com/", "Route 'dev-shop-api': 'https://shop-api-dev.example.com/' is not a host name. Leave out https:// and the path.")]
    [InlineData("Routes:dev-shop-api:Metadata:Bogus", "true", "Route 'dev-shop-api' has an unknown Metadata key 'Bogus'. Known keys: Environment, Cors, Mock, CacheSeconds, Disabled, SplitCluster, SplitPercent, OpenApi, KeepPrefix, RedirectBarePath, RequireToken, RequireApiKey, CacheIgnoreCookies.")]
    [InlineData("Routes:dev-shop-api:Metadata:OpenApi", "swagger/v1/swagger.json", "Route 'dev-shop-api' has OpenApi 'swagger/v1/swagger.json'. Write it like '/swagger/v1/swagger.json'.")]
    [InlineData("Routes:dev-shop-api:Metadata:OpenApi", "/swagger/v1/swagger.json?x=1", "Route 'dev-shop-api' has OpenApi '/swagger/v1/swagger.json?x=1'. Write it like '/swagger/v1/swagger.json'.")]
    [InlineData("Routes:dev-shop-api:Metadata:OpenApi", "/swagger/v1/swagger.json#x", "Route 'dev-shop-api' has OpenApi '/swagger/v1/swagger.json#x'. Write it like '/swagger/v1/swagger.json'.")]
    [InlineData("Routes:dev-shop-api:Metadata:OpenApi", "/swagger/../swagger.json", "Route 'dev-shop-api' has OpenApi '/swagger/../swagger.json'. Write it like '/swagger/v1/swagger.json'.")]
    [InlineData("Routes:dev-shop-api:Metadata:OpenApi", "/swagger/{version}/swagger.json", "Route 'dev-shop-api' has OpenApi '/swagger/{version}/swagger.json'. Write it like '/swagger/v1/swagger.json'.")]
    [InlineData("Routes:dev-shop-api:Metadata:OpenApi", "/swagger/v1/swagger.json ", "Route 'dev-shop-api' has OpenApi '/swagger/v1/swagger.json '. Write it like '/swagger/v1/swagger.json'.")]
    [InlineData("Routes:dev-shop-api:Metadata:OpenApi", "/swagger//v1/swagger.json", "Route 'dev-shop-api' has OpenApi '/swagger//v1/swagger.json'. Write it like '/swagger/v1/swagger.json'.")]
    [InlineData("Routes:dev-shop-api:Metadata:RedirectBarePath", "yes", "Route 'dev-shop-api': Metadata 'RedirectBarePath' is 'yes'. Use 'true' or 'false'.")]
    [InlineData("Routes:dev-shop-api:CorsPolicy", "gateway-cors", "Route 'dev-shop-api' has a CorsPolicy, which this gateway doesn't use. Add a rule to the section Cors and its name to Metadata as \"Cors\".")]
    [InlineData("Routes:dev-shop-api:Metadata:Environment", "dev shop", "Route 'dev-shop-api': Metadata 'Environment' is 'dev shop'. Use one word, such as 'dev'.")]
    [InlineData("Routes:dev-shop-api:Match:Path", null, "Route 'dev-shop-api' requires Hosts or Path specified. Set the Path to '/{**catchall}' to match all requests.")]
    [InlineData("Clusters:dev-shop-api:LoadBalancingPolicy", "Nope", "No matching ILoadBalancingPolicy found for the load balancing policy 'Nope' set on the cluster 'dev-shop-api'.")]
    [InlineData("Gateway:BackendTimeout", "soon", "Failed to convert configuration value 'soon' at 'Gateway:BackendTimeout' to type 'System.TimeSpan'.")]
    [InlineData("Gateway:ShowTraffic", "yes", "Gateway:ShowTraffic is 'yes'. Use 'true' or 'false'.")]
    [InlineData("Gateway:BackendTimeout", "240", "Gateway:BackendTimeout is 240 days. Write 15 seconds as '00:00:15'.")]
    [InlineData("Routes:dev-shop-api:Order", "many", "Route 'dev-shop-api': The input string 'many' was not in a correct format.")]
    [InlineData("Clusters:dev-shop-api:HttpClient:MaxConnectionsPerServer", "many", "Cluster 'dev-shop-api': The input string 'many' was not in a correct format.")]
    [InlineData("Clusters:dev-shop-api:HttpRequest:ActivityTimeout", "15", "Cluster 'dev-shop-api': HttpRequest:ActivityTimeout is 15 days. Write 15 seconds as '00:00:15'.")]
    [InlineData("Clusters:dev-shop-api:SessionAffinity:AffinityKeyName", "k", "Cluster 'dev-shop-api' has settings for SessionAffinity, but no Enabled. Set it to 'true' or 'false'.")]
    [InlineData("Clusters:dev-shop-api:HealthCheck:Active:Interval", "00:00:15", "Cluster 'dev-shop-api' has settings for HealthCheck:Active, but no Enabled. Set it to 'true' or 'false'.")]
    [InlineData("Clusters:dev-shop-api:HealthCheck:Passive:ReactivationPeriod", "00:01:00", "Cluster 'dev-shop-api' has settings for HealthCheck:Passive, but no Enabled. Set it to 'true' or 'false'.")]
    [InlineData("Clusters:dev-shop-api:Metadata:X", "1", "Cluster 'dev-shop-api' has an unknown Metadata key 'X'. Known keys: ConsecutiveFailuresHealthPolicy.Threshold, TransportFailureRateHealthPolicy.RateLimit.")]
    [InlineData("Clusters:dev-shop-api:Metadata:ConsecutiveFailuresHealthPolicy.Threshold", "abc", "Cluster 'dev-shop-api': Metadata 'ConsecutiveFailuresHealthPolicy.Threshold' is 'abc'. Use a number.")]
    public void Bad_setting_is_refused_with_one_clear_message(string key, string? value, string expected)
    {
        var result = Check((key, value));

        Assert.Equal([expected], result.Problems);
    }

    [Theory]
    [InlineData("Gateway:Hosts:dev", "admin.example.com", "admin.example.com", "Gateway:Hosts:dev is 'admin.example.com', but Gateway:AdminHost keeps that name for the admin page.")]
    [InlineData("Gateway:Hosts:dev", "ADMIN.example.com:8443", "admin.example.com", "Gateway:Hosts:dev is 'ADMIN.example.com:8443', but Gateway:AdminHost keeps that name for the admin page.")]
    [InlineData("Routes:dev-shop-api:Match:Hosts:0", "admin.example.com", "admin.example.com", "Route 'dev-shop-api': 'admin.example.com' is only for the admin page (Gateway:AdminHost).")]
    [InlineData("Routes:dev-shop-api:Match:Hosts:0", "admin.example.com:8443", "admin.example.com", "Route 'dev-shop-api': 'admin.example.com:8443' is only for the admin page (Gateway:AdminHost).")]
    public void Admin_host_name_is_refused_for_other_hosts_and_routes(string key, string value, string adminHost, string expected)
    {
        var result = Check(("Gateway:AdminHost", adminHost), (key, value));

        Assert.Equal([expected], result.Problems);
    }

    [Theory]
    [InlineData("Clusters:dev-shop-api:Destinations:d1:Address", null,
        "Clusters:dev-shop-api:LoadBalancingPolicy", "RoundRobin",
        "Cluster 'dev-shop-api' has no backends. Add one under Destinations.")]
    [InlineData(
        "Routes:dev-shop-api:Metadata:RequireToken", "true",
        "Routes:dev-shop-api:AuthorizationPolicy", "gateway-token",
        "Route 'dev-shop-api' has both RequireToken and AuthorizationPolicy, so RequireToken would be ignored. Use one of them.")]
    [InlineData(
        "Routes:dev-shop-api:Metadata:Environment", null,
        "Routes:dev-shop-api:Match:Path", "/healthz/x",
        "Route 'dev-shop-api': '/healthz/x' belongs to the gateway itself. Use another path.")]
    [InlineData(
        "Clusters:dev-shop-api:HealthCheck:Active:Enabled", "false",
        "Clusters:dev-shop-api:HealthCheck:Active:Interval", "15",
        "Cluster 'dev-shop-api': HealthCheck:Active:Interval is 15 days. Write 15 seconds as '00:00:15'.")]
    [InlineData(
        "Clusters:dev-shop-api:HealthCheck:Active:Enabled", "false",
        "Clusters:dev-shop-api:HealthCheck:Active:Timeout", "15",
        "Cluster 'dev-shop-api': HealthCheck:Active:Timeout is 15 days. Write 15 seconds as '00:00:15'.")]
    [InlineData(
        "Clusters:dev-shop-api:HealthCheck:Passive:Enabled", "false",
        "Clusters:dev-shop-api:HealthCheck:Passive:ReactivationPeriod", "15",
        "Cluster 'dev-shop-api': HealthCheck:Passive:ReactivationPeriod is 15 days. Write 15 seconds as '00:00:15'.")]
    [InlineData(
        "Clusters:dev-shop-api:HealthCheck:Active:Enabled", "false",
        "Clusters:dev-shop-api:HealthCheck:Active:Path", "healthz",
        "Cluster 'dev-shop-api': the health check path 'healthz' must start with '/'.")]
    [InlineData(
        "Clusters:dev-shop-api:HealthCheck:Active:Enabled", "false",
        "Clusters:dev-shop-api:HealthCheck:Active:Query", "full=1",
        "Cluster 'dev-shop-api': the health check query 'full=1' must start with '?'.")]
    [InlineData(
        "Clusters:dev-shop-api:SessionAffinity:Enabled", "true",
        "Clusters:dev-shop-api:SessionAffinity:AffinityKeyName", "my cookie",
        "Cluster 'dev-shop-api': the AffinityKeyName 'my cookie' can't be used as a cookie name. Use only letters, digits, '-', '_' and '.'.")]
    public void Two_bad_settings_are_refused_with_one_clear_message(
        string key1, string? value1, string key2, string? value2, string expected)
    {
        var result = Check((key1, value1), (key2, value2));

        Assert.Equal([expected], result.Problems);
    }

    [Theory]
    [InlineData("Routes:dev-shop-app:Metadata:Environment", null)]
    [InlineData("Routes:dev-shop-api:Match:Path", "/{**catch-all}")]
    [InlineData("Routes:dev-shop-api:Match:Hosts:0", "*.example.com:8080")]
    [InlineData("Gateway:Hosts:dev", "dev.example.com:8443")]
    [InlineData("Routes:dev-shop-api:Match:Path", "/healthzone/x")]
    [InlineData("Routes:dev-shop-api:Metadata:RequireToken", "true")]
    [InlineData("Clusters:dev-shop-api:HttpRequest:ActivityTimeout", "00:10:00")]
    [InlineData("Clusters:dev-shop-api:Metadata:ConsecutiveFailuresHealthPolicy.Threshold", "3")]
    [InlineData("Clusters:dev-shop-api:Metadata:TransportFailureRateHealthPolicy.RateLimit", "0.5")]
    public void Allowed_single_change_is_not_refused(string key, string? value)
    {
        Assert.Empty(Check((key, value)).Problems);
    }

    [Theory]
    [InlineData("Routes:dev-shop-app:Match:Path", "/shop/api/{**catch-all}", "Routes:dev-shop-app:Match:Methods:0", "POST", null, null)]
    [InlineData("Routes:dev-shop-app:Match:Path", "/shop/api/{**catch-all}", "Routes:dev-shop-app:Match:Hosts:0", "app.example.com", "Routes:dev-shop-api:Match:Hosts:0", "api.example.com")]
    [InlineData("Routes:dev-shop-app:Match:Path", "/shop/api/{**catch-all}", "Routes:dev-shop-app:Order", "1", null, null)]
    [InlineData("Routes:dev-shop-app:Match:Path", "/shop/api/{**catch-all}", "Routes:dev-shop-app:Match:Headers:0:Name", "X-Test", "Routes:dev-shop-app:Match:Headers:0:Values:0", "1")]
    [InlineData("Routes:dev-shop-app:Match:Path", "/shop/api/{**catch-all}", "Routes:dev-shop-app:Metadata:Environment", "qa", null, null)]
    [InlineData("Routes:dev-shop-app:Match:Path", "/shop/api/{**catch-all}", "Routes:dev-shop-app:Match:Hosts:0", "shop.example.com", null, null)]
    [InlineData("Routes:dev-shop-api:Match:Path", "/shop/api/{**rest}", "Routes:dev-shop-api:Metadata:KeepPrefix", "true", null, null)]
    [InlineData("Routes:dev-shop-api:Match:Path", "/shop/api/{**rest}", "Routes:dev-shop-api:Transforms:0:PathPattern", "/shop/api/{**rest}", null, null)]
    [InlineData("Routes:dev-shop-api:Metadata:RequireToken", "false", "Routes:dev-shop-api:AuthorizationPolicy", "default", null, null)]
    [InlineData("Routes:dev-shop-api:Match:Path", "/shop/x/{id}", "Routes:dev-shop-app:Match:Path", "/shop/x/{id:int}", null, null)]
    [InlineData("Routes:dev-shop-app:Match:Path", "/shop/api/{**catch-all}", "Routes:dev-shop-api:Match:Methods:0", "GET", null, null)]
    [InlineData("Clusters:dev-shop-api:HealthCheck:Active:Enabled", "true", "Clusters:dev-shop-api:HealthCheck:Active:Interval", "00:00:15", null, null)]
    [InlineData("Clusters:dev-shop-api:HealthCheck:Active:Enabled", "true", "Clusters:dev-shop-api:HealthCheck:Active:Path", "/healthz", null, null)]
    [InlineData("Clusters:dev-shop-api:HealthCheck:Active:Enabled", "true", "Clusters:dev-shop-api:HealthCheck:Active:Query", "?full=1", null, null)]
    [InlineData("Clusters:dev-shop-api:SessionAffinity:Enabled", "false", "Clusters:dev-shop-api:SessionAffinity:AffinityKeyName", "x y", null, null)]
    [InlineData("Clusters:dev-shop-api:SessionAffinity:Enabled", "true", "Clusters:dev-shop-app:SessionAffinity:Enabled", "true", null, null)]
    public void Allowed_changes_are_not_refused(
        string key1, string? value1, string? key2, string? value2, string? key3, string? value3)
    {
        Assert.Empty(Check((key1, value1), (key2, value2), (key3, value3)).Problems);
    }

    [Fact]
    public void Clean_nested_settings_are_not_refused()
    {
        var result = Check(
            ("Clusters:dev-shop-api:HealthCheck:Passive:Enabled", "true"),
            ("Clusters:dev-shop-api:HttpRequest:ActivityTimeout", "00:01:00"),
            ("Clusters:dev-shop-api:HttpClient:MaxConnectionsPerServer", "5"),
            ("Clusters:dev-shop-api:SessionAffinity:Enabled", "true"),
            ("Clusters:dev-shop-api:SessionAffinity:AffinityKeyName", "k"),
            ("Routes:dev-shop-api:Match:Headers:0:Name", "X-A"),
            ("Routes:dev-shop-api:Match:Headers:0:Mode", "Exists"),
            ("Clusters:dev-shop-api:Destinations:d1:Metadata:any", "x"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Clusters_with_different_affinity_names_are_not_refused()
    {
        var result = Check(
            ("Clusters:dev-shop-api:SessionAffinity:Enabled", "true"),
            ("Clusters:dev-shop-api:SessionAffinity:AffinityKeyName", "api"),
            ("Clusters:dev-shop-app:SessionAffinity:Enabled", "true"),
            ("Clusters:dev-shop-app:SessionAffinity:AffinityKeyName", "app"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Same_affinity_name_in_a_disabled_cluster_is_not_refused()
    {
        var result = Check(
            ("Clusters:dev-shop-api:SessionAffinity:Enabled", "true"),
            ("Clusters:dev-shop-api:SessionAffinity:AffinityKeyName", "sticky"),
            ("Clusters:dev-shop-app:SessionAffinity:Enabled", "false"),
            ("Clusters:dev-shop-app:SessionAffinity:AffinityKeyName", "sticky"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Two_clusters_with_the_same_affinity_name_are_refused_also_in_another_case()
    {
        var result = Check(
            ("Clusters:dev-shop-api:SessionAffinity:Enabled", "true"),
            ("Clusters:dev-shop-api:SessionAffinity:AffinityKeyName", "sticky"),
            ("Clusters:dev-shop-app:SessionAffinity:Enabled", "true"),
            ("Clusters:dev-shop-app:SessionAffinity:AffinityKeyName", "Sticky"));

        Assert.Equal(
            ["Clusters 'dev-shop-api', 'dev-shop-app' have the same AffinityKeyName 'sticky', so users would jump between backends. Give each cluster its own, or leave it out."],
            result.Problems);
    }

    [Fact]
    public void Same_path_differing_only_in_case_is_refused()
    {
        var result = Check(("Routes:dev-shop-app:Match:Path", "/SHOP/api/{**catch-all}"));

        Assert.Equal(
            ["Routes 'dev-shop-api' and 'dev-shop-app' both match /dev/shop/api/{**catch-all}. Change the path, host, method or order of one of them."],
            result.Problems);
    }

    [Fact]
    public void Same_path_with_different_parameter_names_is_refused()
    {
        var result = Check(
            ("Routes:dev-shop-api:Match:Path", "/shop/x/{id}"),
            ("Routes:dev-shop-app:Match:Path", "/shop/x/{name}/"));

        Assert.Equal(
            ["Routes 'dev-shop-api' and 'dev-shop-app' both match /dev/shop/x/{id}. Change the path, host, method or order of one of them."],
            result.Problems);
    }

    [Fact]
    public void Same_path_with_overlapping_methods_is_refused()
    {
        var result = Check(
            ("Routes:dev-shop-app:Match:Path", "/shop/api/{**catch-all}"),
            ("Routes:dev-shop-api:Match:Methods:0", "GET"),
            ("Routes:dev-shop-app:Match:Methods:0", "GET"),
            ("Routes:dev-shop-app:Match:Methods:1", "POST"));

        Assert.Equal(
            ["Routes 'dev-shop-api' and 'dev-shop-app' both match /dev/shop/api/{**catch-all}. Change the path, host, method or order of one of them."],
            result.Problems);
    }

    [Fact]
    public void Two_routes_with_only_the_same_host_are_refused()
    {
        var result = Check(
            ("Routes:dev-shop-api:Match:Path", null),
            ("Routes:dev-shop-app:Match:Path", null),
            ("Routes:dev-shop-api:Match:Hosts:0", "shop.example.com"),
            ("Routes:dev-shop-app:Match:Hosts:0", "shop.example.com"));

        Assert.Equal(
            ["Routes 'dev-shop-api' and 'dev-shop-app' both match /{**catch-all}. Change the path, host, method or order of one of them."],
            result.Problems);
    }

    [Theory]
    [InlineData("/gateway/status")]
    [InlineData("/Gateway/{**catch-all}")]
    [InlineData("/healthz")]
    public void Paths_of_the_gateway_itself_are_refused(string path)
    {
        var result = Check(
            ("Routes:dev-shop-api:Metadata:Environment", null),
            ("Routes:dev-shop-api:Match:Path", path));

        Assert.Equal([$"Route 'dev-shop-api': '{path}' belongs to the gateway itself. Use another path."], result.Problems);
    }

    [Fact]
    public void Same_hosts_in_different_case_are_refused()
    {
        var result = Check(
            ("Routes:dev-shop-app:Match:Path", "/shop/api/{**catch-all}"),
            ("Routes:dev-shop-api:Match:Hosts:0", "Shop.Example.com"),
            ("Routes:dev-shop-app:Match:Hosts:0", "shop.example.com"));

        Assert.Equal(
            ["Routes 'dev-shop-api' and 'dev-shop-app' both match /dev/shop/api/{**catch-all}. Change the path, host, method or order of one of them."],
            result.Problems);
    }

    [Fact]
    public void Host_mode_routes_with_the_same_host_and_path_are_refused()
    {
        var result = Check(
            ("Gateway:Hosts:dev", "gw.example.com"),
            ("Gateway:Hosts:qa", "gw.example.com"),
            ("Routes:qa-shop-api:ClusterId", "qa-shop-api"),
            ("Routes:qa-shop-api:Match:Path", "/shop/api/{**catch-all}"),
            ("Routes:qa-shop-api:Metadata:Environment", "qa"),
            ("Clusters:qa-shop-api:Destinations:d1:Address", "https://shop-api-qa.example.com/"));

        Assert.Equal(
            ["Routes 'dev-shop-api' and 'qa-shop-api' both match /shop/api/{**catch-all}. Change the path, host, method or order of one of them."],
            result.Problems);
    }

    [Fact]
    public void Metadata_as_a_text_is_a_problem()
    {
        // Without this check the route would start without its environment and its key check.
        var result = Check(("Routes:dev-shop-api:Metadata", "true"));

        Assert.Contains(
            "Route 'dev-shop-api' has the text 'true' in 'Metadata', but a list or an object belongs there.",
            result.Problems);
    }

    [Fact]
    public void Two_mistakes_are_both_listed()
    {
        var result = Check(
            ("Routes:dev-shop-api:Bogus", "x"),
            ("Routes:dev-shop-api:Match:Path", "shop/api/{**catch-all}"));

        Assert.Equal(
            [
                "Route 'dev-shop-api' has an unknown setting 'Bogus'.",
                "Route 'dev-shop-api': the path 'shop/api/{**catch-all}' must start with '/'.",
            ],
            result.Problems);
    }

    [Theory]
    [InlineData("https://admin:{0}@shop-api-dev.example.com/")]
    [InlineData("admin:{0}@shop-api-dev.example.com/")]
    [InlineData("https://admin:{0}@/")]
    public void A_password_in_an_address_is_not_printed(string address)
    {
        const string password = "s3cr3t-pass";
        var result = Check(
            ("Clusters:dev-shop-api:Destinations:d1:Address", string.Format(address, password)),
            ("Routes:dev-shop-api:Match:Path", "shop/api/{**catch-all}"));

        Assert.Equal(
            [
                "Cluster 'dev-shop-api', backend 'd1': the address contains a user name or password. Remove it.",
                "Route 'dev-shop-api': the path 'shop/api/{**catch-all}' must start with '/'.",
            ],
            result.Problems);
        Assert.DoesNotContain(password, string.Join("\n", result.Problems));
    }

    [Fact]
    public void Removing_all_routes_of_an_environment_is_reported_once()
    {
        var oldRoute = new RouteConfig
        {
            RouteId = "qa-shop-api",
            ClusterId = "qa-shop-api",
            Match = new RouteMatch { Path = "/shop/api/{**catch-all}" },
            Metadata = new Dictionary<string, string> { ["Environment"] = "qa" },
        };

        var result = Check([oldRoute]);

        Assert.Equal(
            ["All routes of environment 'qa' are gone. If that is right, restart the gateway to use the change."],
            result.Problems);
    }

    [Fact]
    public void Many_routes_with_different_paths_are_checked_quickly()
    {
        var settings = new Dictionary<string, string?>();
        for (var i = 0; i < 500; i++)
        {
            settings[$"ReverseProxy:Routes:bulk-{i}:ClusterId"] = "bulk";
            settings[$"ReverseProxy:Routes:bulk-{i}:Match:Path"] = $"/bulk/{i}/x";
        }

        settings["ReverseProxy:Clusters:bulk:Destinations:d1:Address"] = "https://bulk.example.com/";

        var stopwatch = Stopwatch.StartNew();
        var result = CheckSettings(settings);
        stopwatch.Stop();

        Assert.Empty(result.Problems);
        Assert.Equal(500, result.Routes.Count);
        // It takes about 0.2 seconds. The limit leaves room for a busy build machine.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Checking took {stopwatch.Elapsed}.");
    }

    [Fact]
    public void Client_of_a_route_without_RequireApiKey_is_refused()
    {
        var result = Check(
            ("Clients:a:Keys:0", ValidHash),
            ("Clients:a:Routes:0", "dev-shop-api"));

        Assert.Equal(
            ["Client 'a' names the route 'dev-shop-api', which doesn't need a key. Add \"RequireApiKey\": \"true\" to it, or remove it here."],
            result.Problems);
    }

    [Fact]
    public void Bad_route_does_not_add_problems_about_clients_that_name_it()
    {
        var result = Check(
            ("Routes:dev-shop-api:Match:Path", "shop/api/{**catch-all}"),
            ("Clients:a:Keys:0", ValidHash),
            ("Clients:a:Routes:0", "dev-shop-api"));

        Assert.Equal(
            ["Route 'dev-shop-api': the path 'shop/api/{**catch-all}' must start with '/'."],
            result.Problems);
    }

    [Fact]
    public void Route_with_mock_and_no_cluster_is_fine()
    {
        var result = Check(
            ("Routes:dev-shop-api:ClusterId", null),
            ("Routes:dev-shop-api:Metadata:Mock", "x"),
            ("Mocks:x:Body", "ok"));

        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Route_without_cluster_or_mock_is_refused()
    {
        var result = Check(("Routes:dev-shop-api:ClusterId", null));

        Assert.Equal(["Route 'dev-shop-api' has no ClusterId."], result.Problems);
    }

    [Fact]
    public void Route_with_mock_and_unknown_cluster_is_refused()
    {
        var result = Check(
            ("Routes:dev-shop-api:ClusterId", "dev-shop-other"),
            ("Routes:dev-shop-api:Metadata:Mock", "x"),
            ("Mocks:x:Body", "ok"));

        Assert.Equal(
            ["Route 'dev-shop-api' uses cluster 'dev-shop-other', which doesn't exist."],
            result.Problems);
    }

    [Fact]
    public async Task Gateway_really_uses_the_allowlist_when_it_connects()
    {
        using var production = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Production"));
        using var client = production.Services.GetRequiredService<IForwarderHttpClientFactory>()
            .CreateClient(new ForwarderHttpClientContext { ClusterId = "x", NewConfig = HttpClientConfig.Empty });

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://localhost:1/"), CancellationToken.None));

        Assert.Contains("add 'localhost' to Gateway:AllowedBackends", error.Message);
    }
}
