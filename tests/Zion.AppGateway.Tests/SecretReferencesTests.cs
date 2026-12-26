using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace Zion.AppGateway.Tests;

public sealed class SecretHeaderBackend : IAsyncLifetime
{
    private WebApplication? _app;

    public string Address { get; private set; } = "";

    public ConcurrentQueue<string> Keys { get; } = new();

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        ((IApplicationBuilder)_app).Run(async ctx =>
        {
            Keys.Enqueue(ctx.Request.Headers["X-Backend-Key"].ToString());
            await ctx.Response.WriteAsync("ok");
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
}

public sealed class SecretReferencesTests(SecretHeaderBackend backend) : IClassFixture<SecretHeaderBackend>
{
    private const string AdminHost = "admin.example.test";
    private const string AdminBase = "https://admin.example.test";
    private const string AppsBase = "https://apps.example.test";
    private const string SetKey = "ReverseProxy:Routes:dev-shop-api:Transforms:0:Set";
    private const string RouteTemplate = """{"ReverseProxy":{"Routes":{"dev-shop-api":{"ClusterId":"dev-shop-api","Match":{"Path":"/shop/api/{**catch-all}"},"Transforms":[{"RequestHeader":"X-Backend-Key","Set":"REFERENCE"}]}},"Clusters":{"dev-shop-api":{"Destinations":{"d1":{"Address":"ADDRESS"}}}}}}""";

    private static IConfiguration Config(string key, string value, string? secret = "abc")
    {
        var settings = new Dictionary<string, string?> { [key] = value, ["Secrets:OtherKey"] = "def" };
        if (secret is not null) settings["Secrets:ShopKey"] = secret;

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    [Theory]
    [InlineData(SetKey, "{secret:ShopKey}")]
    [InlineData("ReverseProxy:Routes:dev-shop-api:Transforms:0:Append", "{secret:ShopKey}")]
    [InlineData(SetKey, "Bearer {secret:ShopKey}")]
    [InlineData(SetKey, "{secret:ShopKey}{secret:OtherKey}")]
    [InlineData(SetKey, "{SECRET:shopkey}")]
    public void Valid_references_have_no_problems(string key, string value)
    {
        Assert.Empty(SecretReferences.Problems(Config(key, value)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_empty_or_blank_secret_names_the_key_and_setting(string? value)
    {
        var problem = Assert.Single(SecretReferences.Problems(Config(SetKey, "{secret:ShopKey}", value)));

        Assert.Contains(SetKey, problem);
        Assert.Contains("'ShopKey'", problem);
        Assert.Contains("Secrets__ShopKey", problem);
    }

    [Fact]
    public void A_key_vault_or_line_break_problem_does_not_print_the_value()
    {
        const string vault = "@Microsoft.KeyVault(SecretUri=https://example.test/secrets/ShopKey/)";
        var vaultProblem = Assert.Single(SecretReferences.Problems(Config(SetKey, "{secret:ShopKey}", vault)));
        var lineProblem = Assert.Single(SecretReferences.Problems(Config(SetKey, "{secret:ShopKey}", "abc\n")));

        Assert.Contains("Key Vault", vaultProblem);
        Assert.DoesNotContain(vault, vaultProblem);
        Assert.Contains("line break", lineProblem);
        Assert.DoesNotContain("abc", lineProblem);
    }

    [Theory]
    [InlineData("{secret:Shop-Key}")]
    [InlineData("{secret:}")]
    [InlineData("{secret: ShopKey}")]
    [InlineData("{secret:Shop__Key}")]
    [InlineData("{secret:ShopKey")]
    public void A_malformed_reference_is_reported_as_a_wrong_way(string value)
    {
        var problem = Assert.Single(SecretReferences.Problems(Config(SetKey, value)));

        Assert.Contains("in a wrong way", problem);
    }

    [Theory]
    [InlineData("ReverseProxy:Routes:x:Match:Path")]
    [InlineData("ReverseProxy:Clusters:x:Destinations:d1:Address")]
    [InlineData("Mocks:m:Body")]
    [InlineData("ReverseProxy:Routes:x:Transforms:0:RequestHeader")]
    public void A_reference_outside_Set_and_Append_is_refused(string key)
    {
        var problem = Assert.Single(SecretReferences.Problems(Config(key, "{secret:ShopKey}")));

        Assert.Contains("only in Set and Append", problem);
    }

    [Fact]
    public void A_reference_outside_the_route_sections_is_not_reported()
    {
        Assert.Empty(SecretReferences.Problems(Config("Logging:x", "{secret:ShopKey}")));
    }

    [Fact]
    public void Route_files_refuse_a_Secrets_section_and_point_to_app_settings()
    {
        var (_, problems) = RouteFiles.Load(name => name switch
        {
            "routes.dev.json" => new MemoryStream(Encoding.UTF8.GetBytes("""{"Secrets":{"ShopKey":"abc"}}""")),
            "routes.qa.json" => new MemoryStream(Encoding.UTF8.GetBytes("{}")),
            _ => null,
        });

        var problem = Assert.Single(problems);
        Assert.Contains("routes.dev.json", problem);
        Assert.Contains("app settings", problem);
    }

    [Theory]
    [InlineData("{secret:ShopKey}")]
    [InlineData("Bearer {secret:ShopKey}")]
    public void A_reference_in_an_api_key_header_is_kept_by_remove(string value)
    {
        var json = TransformJson(value);
        var (text, places) = SecretValues.Remove(json);

        Assert.Equal(json, text);
        Assert.Empty(places);
    }

    [Fact]
    public void A_value_with_a_reference_and_a_secret_is_removed()
    {
        var json = TransformJson("{secret:ShopKey}plus-real-secret");
        var (text, places) = SecretValues.Remove(json);
        var result = Encoding.UTF8.GetString(text);

        Assert.Contains(SecretValues.Placeholder, result);
        Assert.DoesNotContain("plus-real-secret", result);
        Assert.Equal(["ReverseProxy:Routes:shop:Transforms:0:Set"], places);
    }

    [Fact]
    public async Task The_gateway_sends_the_secret_value_to_the_backend()
    {
        using var temp = new TempFolder();
        using var gateway = Start(temp, dev: RouteWith(backend.Address), extra: new() { ["Secrets:ShopKey"] = "real-value" });
        using var client = gateway.ClientFor(AppsBase);

        using var response = await client.GetAsync("/shop/api/hello");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("real-value", Assert.Single(backend.Keys));
    }

    [Fact]
    public void A_missing_secret_stops_the_gateway_and_names_it()
    {
        using var temp = new TempFolder();
        using var gateway = Start(temp, dev: RouteWith("http://127.0.0.1:9/"));

        var error = Assert.ThrowsAny<Exception>(() => gateway.ClientFor(AppsBase));

        Assert.Contains("ShopKey", error.ToString());
    }

    [Fact]
    public async Task Admin_pages_and_backup_do_not_show_the_real_secret()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var dev = RouteWith("http://127.0.0.1:9/");
        var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files(dev)), "first"));
        using var gateway = Start(temp, storage, key: key, dev: dev, extra: new() { ["Secrets:ShopKey"] = "real-value" });
        using var client = gateway.ClientFor(AdminBase);

        var data = await TextAsync(client, "/gateway/admin/data", key);
        var version = await TextAsync(client, "/gateway/admin/versions/0001", key);
        var backup = await TextAsync(client, "/gateway/admin/versions/0001/backup", key);

        Assert.DoesNotContain("real-value", data, StringComparison.Ordinal);
        Assert.DoesNotContain("real-value", version, StringComparison.Ordinal);
        Assert.DoesNotContain("real-value", backup, StringComparison.Ordinal);
        var json = JsonNode.Parse(backup)!;
        Assert.Contains("{secret:ShopKey}", json["files"]!["routes.dev.json"]!.GetValue<string>());
        Assert.Empty(json["removed"]!.AsArray());
    }

    [Fact]
    public async Task Publishing_files_with_an_unknown_secret_is_refused_and_changes_nothing()
    {
        using var temp = new TempFolder();
        var storage = Storage(temp);
        var key = ApiKey.Create();
        var store = new RouteStore(storage);
        store.Use(store.Add(Bytes(Files()), "first"));
        using var gateway = Start(temp, storage, key: key);
        using var client = gateway.ClientFor(AdminBase);
        var files = Files(RouteWith("http://127.0.0.1:9/", "{secret:UnknownKey}"));

        using var response = await PostAsync(client, "/gateway/admin/versions", JsonSerializer.Serialize(new { after = "0001", note = (string?)null, files }), key);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problems = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["problems"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
        Assert.Contains(problems, problem => problem.Contains("UnknownKey", StringComparison.Ordinal));
        var check = new RouteStore(storage);
        Assert.Equal("0001", check.Current());
        Assert.Single(check.Versions());
    }

    private static byte[] TransformJson(string value) =>
        Encoding.UTF8.GetBytes("""{"ReverseProxy":{"Routes":{"shop":{"Transforms":[{"RequestHeader":"X-Api-Key","Set":"VALUE"}]}}}}""".Replace("VALUE", value));

    private static string RouteWith(string address, string reference = "{secret:ShopKey}") =>
        RouteTemplate.Replace("REFERENCE", reference).Replace("ADDRESS", address);

    private static string Storage(TempFolder temp)
    {
        var storage = Path.Combine(temp.Dir, "storage");
        Directory.CreateDirectory(storage);
        return storage;
    }

    private static Dictionary<string, string> Files(string dev = "{}", string qa = "{}") =>
        new() { ["routes.dev.json"] = dev, ["routes.qa.json"] = qa };

    private static Dictionary<string, byte[]> Bytes(IReadOnlyDictionary<string, string> files) =>
        files.ToDictionary(pair => pair.Key, pair => Encoding.UTF8.GetBytes(pair.Value));

    private static Gateway Start(TempFolder temp, string? routesFolder = null, string? adminHost = AdminHost, string? key = null, string dev = "{}", string qa = "{}", Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?> { ["Gateway:AllowedBackends:0"] = "127.0.0.1" };
        if (adminHost is not null) settings["Gateway:AdminHost"] = adminHost;
        if (key is not null) settings["Gateway:AdminKeys:0"] = ApiKey.Hash(key);
        if (extra is not null) foreach (var (name, value) in extra) settings[name] = value;

        return new Gateway(temp.Dir, dev, qa, settings, routesFolder);
    }

    private static async Task<string> TextAsync(HttpClient client, string path, string key)
    {
        using var response = await GetAsync(client, path, key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (key is not null) request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key);

        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (key is not null) request.Headers.TryAddWithoutValidation(AdminAccess.KeyHeader, key);

        return await client.SendAsync(request);
    }

    private sealed class Gateway(
        string folder,
        string dev,
        string qa,
        Dictionary<string, string?> settings,
        string? routesFolder) : WebApplicationFactory<Program>
    {
        public HttpClient ClientFor(string baseAddress) =>
            CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(baseAddress), AllowAutoRedirect = false });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            File.WriteAllText(Path.Combine(folder, "routes.dev.json"), dev);
            File.WriteAllText(Path.Combine(folder, "routes.qa.json"), qa);
            builder.UseEnvironment("Production").UseContentRoot(folder).UseSetting(StoredRoutes.SecondsSetting, "3600");
            if (routesFolder is not null)
            {
                builder.UseSetting(StoredRoutes.FolderSetting, routesFolder).UseSetting(StoredRoutes.CopySetting, Path.Combine(folder, "copy"));
            }

            foreach (var (key, value) in settings) builder.UseSetting(key, value ?? "");
        }
    }

    private sealed class TempFolder : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("zion-secret-");

        public string Dir => _dir.FullName;

        public void Dispose()
        {
            try { _dir.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
