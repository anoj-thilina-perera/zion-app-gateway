using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Yarp.ReverseProxy;

namespace Zion.AppGateway.Tests;

/// <summary>A real backend that answers with OpenAPI 3 and Swagger 2 documents, gzip, 404 and a big one.</summary>
public sealed class ApiDocsBackend : IAsyncLifetime
{
    public const string OpenApi3 = """{"openapi":"3.0.1","info":{"title":"backend","version":"1"},"servers":[{"url":"https://backend.example"}]}""";
    public const string Swagger2 = """{"swagger":"2.0","info":{"title":"backend","version":"1"},"host":"backend.example","schemes":["https"],"basePath":"/old"}""";
    public const string Twice = """{"openapi":"3.0.1","openapi":"3.0.1"}""";
    public const int BigSize = 5 * 1024 * 1024 + 100;

    private WebApplication? _app;

    public string Address { get; private set; } = "";

    public string Big { get; } = $$"""{"openapi":"3.0.1","info":{"title":"{{new string('x', BigSize)}}","version":"1"},"servers":[{"url":"https://backend.example"}]}""";

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        ((IApplicationBuilder)_app).Run(async context =>
        {
            var path = context.Request.Path.Value ?? "";
            if (path.EndsWith("/twice.json", StringComparison.Ordinal))
            {
                await JsonAsync(context, Twice);
            }
            else if (path.EndsWith("/gzip.json", StringComparison.Ordinal))
            {
                if (context.Request.Headers.ContainsKey("Range") || context.Request.Headers.ContainsKey("If-None-Match")
                    || context.Request.Headers.ContainsKey("If-Modified-Since"))
                {
                    context.Response.StatusCode = StatusCodes.Status304NotModified;
                }
                else if (context.Request.Headers.ContainsKey("Accept-Encoding"))
                {
                    context.Response.Headers["Content-Encoding"] = "gzip";
                    context.Response.ContentType = "application/json";
                    await using var gzip = new GZipStream(context.Response.Body, CompressionLevel.Fastest, leaveOpen: true);
                    await gzip.WriteAsync(Encoding.UTF8.GetBytes(OpenApi3));
                }
                else
                {
                    await JsonAsync(context, OpenApi3);
                }
            }
            else if (path.EndsWith("/swagger-v2.json", StringComparison.Ordinal))
            {
                await JsonAsync(context, Swagger2);
            }
            else if (path.EndsWith("/plain.txt", StringComparison.Ordinal))
            {
                context.Response.ContentType = "text/plain";
                context.Response.Headers["ETag"] = "\"plain\"";
                await context.Response.WriteAsync("not json");
            }
            else if (path.EndsWith("/missing.json", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await JsonAsync(context, OpenApi3);
            }
            else if (path.EndsWith("/big.json", StringComparison.Ordinal))
            {
                var bytes = Encoding.UTF8.GetBytes(Big);
                context.Response.ContentType = "application/json";
                context.Response.Headers["ETag"] = "\"big\"";
                context.Response.ContentLength = bytes.Length;
                await context.Response.Body.WriteAsync(bytes);
            }
            else
            {
                await JsonAsync(context, OpenApi3);
            }
        });
        await _app.StartAsync();
        Address = _app.Urls.First() + "/";
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private static async Task JsonAsync(HttpContext context, string json)
    {
        context.Response.ContentType = "application/json";
        context.Response.Headers["ETag"] = "\"doc\"";
        context.Response.Headers["Last-Modified"] = "Wed, 21 Oct 2015 07:28:00 GMT";
        context.Response.ContentLength = Encoding.UTF8.GetByteCount(json);
        await context.Response.WriteAsync(json);
    }
}

public sealed class ApiDocsTests(ApiDocsBackend backend) : IClassFixture<ApiDocsBackend>
{
    private const string DocPath = "/swagger/v1/swagger.json";

    [Fact]
    public async Task Path_mode_lists_routes_with_the_environment_in_the_document_path()
    {
        var settings = Api(DocPath);
        settings["ReverseProxy:Routes:orders-api:Metadata:Environment"] = "dev";
        using var factory = Gateway("Development", settings);
        using var client = Client(factory);
        var html = await client.GetStringAsync("/gateway/docs/");
        Assert.Contains("\"title\":\"orders-api\"", html);
        Assert.Contains("\"url\":\"dev/orders/api/swagger/v1/swagger.json\"", html);
        using var response = await client.GetAsync("/dev/orders/api/swagger/v1/swagger.json");
        Assert.Equal("/dev/orders/api", JsonNode.Parse(await response.Content.ReadAsStringAsync())!["servers"]![0]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Host_mode_lists_only_routes_of_the_request_host()
    {
        var settings = Api(DocPath);
        settings["ReverseProxy:Routes:orders-api:Metadata:Environment"] = "dev";
        settings["Gateway:Hosts:dev"] = "dev.example.test";
        using var factory = Gateway("Development", settings);
        using var dev = Client(factory, "https://dev.example.test");
        var html = await dev.GetStringAsync("/gateway/docs/");
        Assert.Contains("\"url\":\"orders/api/swagger/v1/swagger.json\"", html);
        using var response = await dev.GetAsync("/orders/api/swagger/v1/swagger.json");
        Assert.Equal("/orders/api", JsonNode.Parse(await response.Content.ReadAsStringAsync())!["servers"]![0]!["url"]!.GetValue<string>());
        using var other = Client(factory, "https://other.example.test");
        var otherHtml = await other.GetStringAsync("/gateway/docs/");
        Assert.DoesNotContain("\"url\":\"", otherHtml);
        Assert.Contains("OpenApi", otherHtml);
    }

    [Fact]
    public async Task Disabled_and_mocked_routes_are_not_in_the_list()
    {
        var settings = new Dictionary<string, string?>();
        AddRoute(settings, "shown", "/shown/api/{**catch-all}", DocPath);
        AddRoute(settings, "disabled", "/disabled/api/{**catch-all}", DocPath);
        settings["ReverseProxy:Routes:disabled:Metadata:Disabled"] = "true";
        AddRoute(settings, "mocked", "/mocked/api/{**catch-all}", DocPath);
        settings["ReverseProxy:Routes:mocked:Metadata:Mock"] = "local";
        settings["Mocks:local:Body"] = "{}";
        using var factory = Gateway("Development", settings);
        using var client = Client(factory);
        var html = await client.GetStringAsync("/gateway/docs/");
        Assert.Contains("\"title\":\"shown\"", html);
        Assert.DoesNotContain("\"title\":\"disabled\"", html);
        Assert.DoesNotContain("\"title\":\"mocked\"", html);
    }

    [Fact]
    public async Task With_no_documents_the_page_says_to_add_OpenApi_metadata()
    {
        using var factory = Gateway("Development", new Dictionary<string, string?>());
        using var client = Client(factory);
        foreach (var path in new[] { "/gateway/docs", "/gateway/docs/" })
        {
            var html = await client.GetStringAsync(path);
            Assert.Contains("OpenApi", html);
            Assert.Contains("Metadata", html);
            Assert.Contains("/swagger/v1/swagger.json", html);
        }
    }

    [Fact]
    public async Task Docs_are_404_in_Production_by_default_and_on_with_ShowDocs()
    {
        using (var factory = Gateway("Production", Api(DocPath)))
        {
            using var client = Client(factory);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/gateway/docs/")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/gateway/docs/scalar.js")).StatusCode);
        }

        var settings = Api(DocPath);
        settings["Gateway:ShowDocs"] = "true";
        using (var factory = Gateway("Production", settings))
        {
            using var client = Client(factory);
            var response = await client.GetAsync("/gateway/docs/");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("\"title\":\"orders-api\"", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task A_route_change_shows_up_on_the_next_page_load()
    {
        var provider = new MutableProvider();
        provider.Put("ReverseProxy:Routes:api:Metadata:OpenApi", DocPath);
        using var factory = Gateway("Development", new Dictionary<string, string?>(), provider);
        using var client = Client(factory);
        var lookup = factory.Services.GetRequiredService<IProxyStateLookup>();
        Assert.Contains("\"url\":\"shop/api/swagger/v1/swagger.json\"", await client.GetStringAsync("/gateway/docs/"));
        provider.Put("ReverseProxy:Routes:api:Metadata:OpenApi", "/swagger-v2.json");
        Reload(factory);
        await WaitUntilAsync(() => lookup.GetRoutes().Any(route => route.Config.Metadata?.GetValueOrDefault("OpenApi") == "/swagger-v2.json"));
        var html = await client.GetStringAsync("/gateway/docs/");
        Assert.Contains("\"url\":\"shop/api/swagger-v2.json\"", html);
        Assert.DoesNotContain("swagger/v1/swagger.json", html);
    }

    [Fact]
    public async Task OpenAPI3_server_becomes_the_public_path_and_length_headers_are_removed()
    {
        using var factory = Gateway("Development", Api(DocPath));
        using var client = Client(factory);
        using var response = await client.GetAsync("/orders/api/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(Encoding.UTF8.GetByteCount(text), response.Content.Headers.ContentLength ?? Encoding.UTF8.GetByteCount(text));
        var json = JsonNode.Parse(text)!;
        Assert.Single(json["servers"]!.AsArray());
        Assert.Equal("/orders/api", json["servers"]![0]!["url"]!.GetValue<string>());
        Assert.Null(response.Headers.ETag);
        Assert.Null(response.Content.Headers.LastModified);
    }

    [Fact]
    public async Task Swagger2_basePath_becomes_the_public_path_and_host_and_schemes_are_removed()
    {
        using var factory = Gateway("Development", Api("/swagger-v2.json"));
        using var client = Client(factory);
        using var response = await client.GetAsync("/orders/api/swagger-v2.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal("/orders/api", json["basePath"]!.GetValue<string>());
        Assert.False(json.ContainsKey("host"));
        Assert.False(json.ContainsKey("schemes"));
    }

    [Fact]
    public async Task Non_json_and_404_documents_pass_unchanged_with_their_headers()
    {
        using (var factory = Gateway("Development", Api("/plain.txt")))
        using (var client = Client(factory))
        using (var response = await client.GetAsync("/orders/api/plain.txt"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("not json", await response.Content.ReadAsStringAsync());
            Assert.Equal("\"plain\"", response.Headers.ETag?.ToString());
        }

        using (var factory = Gateway("Development", Api("/missing.json")))
        using (var client = Client(factory))
        using (var response = await client.GetAsync("/orders/api/missing.json"))
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Contains("backend.example", body);
            Assert.Equal("\"doc\"", response.Headers.ETag?.ToString());
            Assert.NotNull(response.Content.Headers.LastModified);
            Assert.Equal(Encoding.UTF8.GetByteCount(body), response.Content.Headers.ContentLength);
        }
    }

    [Fact]
    public async Task A_document_with_a_property_twice_passes_unchanged()
    {
        using var factory = Gateway("Development", Api("/twice.json"));
        using var client = Client(factory);

        Assert.Equal(ApiDocsBackend.Twice, await client.GetStringAsync("/orders/api/twice.json"));
    }

    [Fact]
    public async Task A_backend_that_is_down_gets_the_error_page_of_the_gateway()
    {
        var settings = Api(DocPath);
        settings["ReverseProxy:Routes:orders-api:ClusterId"] = "gone";
        settings["ReverseProxy:Clusters:gone:Destinations:d1:Address"] = "http://127.0.0.1:9/";
        using var factory = Gateway("Production", settings);
        using var client = Client(factory);

        using var response = await client.GetAsync("/orders/api" + DocPath);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("The backend did not answer.", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_service_with_a_host_name_to_itself_is_listed_too()
    {
        var settings = Api(DocPath);
        settings["ReverseProxy:Routes:orders-api:Match:Path"] = "/{**catch-all}";
        settings["ReverseProxy:Routes:orders-api:Match:Hosts:0"] = "orders.example.test";
        using var factory = Gateway("Development", settings);
        using var client = Client(factory, "https://orders.example.test");

        Assert.Contains("\"url\":\"swagger/v1/swagger.json\"", await client.GetStringAsync("/gateway/docs/"));
        var json = JsonNode.Parse(await client.GetStringAsync(DocPath))!;
        Assert.Equal("/", json["servers"]![0]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Gzip_Range_and_If_headers_do_not_change_the_document()
    {
        using var factory = Gateway("Development", Api("/gzip.json"));
        using var client = Client(factory);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/orders/api/gzip.json");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
        request.Headers.Range = new RangeHeaderValue(0, 1);
        request.Headers.TryAddWithoutValidation("If-None-Match", "\"x\"");
        request.Headers.TryAddWithoutValidation("If-Modified-Since", "Wed, 21 Oct 2015 07:28:00 GMT");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal("/orders/api", JsonNode.Parse(await response.Content.ReadAsStringAsync())!["servers"]![0]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_document_bigger_than_5_MB_is_passed_unchanged()
    {
        using var factory = Gateway("Development", Api("/big.json"));
        using var client = Client(factory);
        using var response = await client.GetAsync("/orders/api/big.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(backend.Big, await response.Content.ReadAsStringAsync());
        Assert.True(backend.Big.Length > 5 * 1024 * 1024);
        Assert.Equal("\"big\"", response.Headers.ETag?.ToString());
    }

    [Fact]
    public async Task A_RequireApiKey_route_still_answers_401_without_a_key()
    {
        var key = ApiKey.Create();
        var settings = Api(DocPath);
        settings["ReverseProxy:Routes:orders-api:Metadata:RequireApiKey"] = "true";
        settings["Clients:client:Keys:0"] = ApiKey.Hash(key);
        using var factory = Gateway("Development", settings);
        using var client = Client(factory);
        using (var withoutKey = await client.GetAsync("/orders/api/swagger/v1/swagger.json"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, withoutKey.StatusCode);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "/orders/api/swagger/v1/swagger.json");
        request.Headers.TryAddWithoutValidation("X-Api-Key", key);
        using var withKey = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, withKey.StatusCode);
    }

    [Fact]
    public void Config_problems_stop_the_start()
    {
        using (var factory = Gateway("Development", new Dictionary<string, string?>
        {
            ["ReverseProxy:Routes:orders-api:ClusterId"] = "backend",
            ["ReverseProxy:Routes:orders-api:Match:Path"] = "/orders/api",
            ["ReverseProxy:Routes:orders-api:Metadata:OpenApi"] = DocPath,
        }))
        {
            var exception = Record.Exception(() => Client(factory));
            Assert.NotNull(exception);
            Assert.Contains("Route 'orders-api' has OpenApi '/swagger/v1/swagger.json'. That needs a Path that ends with '/{**catch-all}'.", exception!.ToString());
        }

        var settings = Api(DocPath);
        settings["Gateway:ShowDocs"] = "yes";
        using (var factory = Gateway("Production", settings))
        {
            var exception = Record.Exception(() => Client(factory));
            Assert.NotNull(exception);
            Assert.Contains("Gateway:ShowDocs is 'yes'. Use 'true' or 'false'.", exception!.ToString());
        }
    }

    [Fact]
    public async Task The_page_has_its_safety_headers_and_loads_nothing_from_another_server()
    {
        using var factory = Gateway("Development", Api(DocPath));
        using var client = Client(factory);
        using var response = await client.GetAsync("/gateway/docs/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("connect-src 'self'", csp);
        var html = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"withDefaultFonts\":false", html);
        Assert.Contains("\"telemetry\":false", html);
        Assert.Contains("\"agent\":{\"disabled\":true}", html);
        Assert.Contains("\"mcp\":{\"disabled\":true}", html);
        Assert.Contains("\"showDeveloperTools\":\"never\"", html);
        Assert.DoesNotContain("\"proxyUrl\"", html);
    }

    private WebApplicationFactory<Program> Gateway(string environment, Dictionary<string, string?> settings, MutableProvider? provider = null)
    {
        return new BehaviourGatewayFactory(backend.Address, settings).WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Gateway:AllowedBackends:0", "127.0.0.1");
            builder.UseSetting("Gateway:AllowedBackends:1", "*.example.com");
            if (provider is not null)
            {
                builder.ConfigureAppConfiguration((_, configuration) => configuration.Add(new MutableSource(provider)));
            }
        });
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory, string baseAddress = "http://localhost") =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress), AllowAutoRedirect = false });

    private static Dictionary<string, string?> Api(string openApi) => new()
    {
        ["ReverseProxy:Routes:orders-api:ClusterId"] = "backend",
        ["ReverseProxy:Routes:orders-api:Match:Path"] = "/orders/api/{**catch-all}",
        ["ReverseProxy:Routes:orders-api:Metadata:OpenApi"] = openApi,
    };

    private static void AddRoute(Dictionary<string, string?> settings, string id, string path, string openApi)
    {
        settings[$"ReverseProxy:Routes:{id}:ClusterId"] = "backend";
        settings[$"ReverseProxy:Routes:{id}:Match:Path"] = path;
        settings[$"ReverseProxy:Routes:{id}:Metadata:OpenApi"] = openApi;
    }

    private static void Reload(WebApplicationFactory<Program> factory) =>
        ((IConfigurationRoot)factory.Services.GetRequiredService<IConfiguration>()).Reload();

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100_000 && !condition(); i++)
        {
            await Task.Yield();
        }

        Assert.True(condition(), "The expected state did not happen in time.");
    }

    private sealed class MutableProvider : ConfigurationProvider
    {
        public void Put(string key, string? value) => Data[key] = value;
    }

    private sealed class MutableSource(MutableProvider provider) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => provider;
    }
}
