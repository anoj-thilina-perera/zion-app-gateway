using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Zion.AppGateway.Tests;

/// <summary>A fake Keycloak with independent dev and qa realms and signing keys.</summary>
public sealed class FakeKeycloak : IAsyncLifetime
{
    public const string Audience = "orders";

    private WebApplication? _app;
    private readonly Dictionary<string, RSA> _keys = new(StringComparer.OrdinalIgnoreCase);

    public string BaseAddress { get; private set; } = "";

    public string Authority(string realm) => $"{BaseAddress}/realms/{realm}";

    private string Kid(string realm) => $"{realm}-key";

    public async Task InitializeAsync()
    {
        foreach (var realm in new[] { "dev", "qa" })
        {
            _keys[realm] = RSA.Create(2048);
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        ((IApplicationBuilder)_app).Run(async ctx =>
        {
            var path = ctx.Request.Path.Value ?? "";
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 3
                || segments[0] != "realms"
                || !_keys.TryGetValue(segments[1], out var rsa))
            {
                ctx.Response.StatusCode = 404;
                return;
            }

            var realm = segments[1];
            if (path.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
            {
                await ctx.Response.WriteAsJsonAsync(new Dictionary<string, object>
                {
                    ["issuer"] = Authority(realm),
                    ["jwks_uri"] = $"{Authority(realm)}/certs",
                });
                return;
            }

            if (path.EndsWith("/certs", StringComparison.Ordinal))
            {
                var parameters = rsa.ExportParameters(false);
                await ctx.Response.WriteAsJsonAsync(new Dictionary<string, object>
                {
                    ["keys"] = new[]
                    {
                        new Dictionary<string, object>
                        {
                            ["kty"] = "RSA",
                            ["use"] = "sig",
                            ["kid"] = Kid(realm),
                            ["alg"] = "RS256",
                            ["n"] = Base64UrlEncoder.Encode(parameters.Modulus!),
                            ["e"] = Base64UrlEncoder.Encode(parameters.Exponent!),
                        },
                    },
                });
                return;
            }

            ctx.Response.StatusCode = 404;
        });
        await _app.StartAsync();
        BaseAddress = _app.Urls.First();
    }

    public string CreateToken(
        string realm,
        string audience,
        DateTime? expires = null,
        string? signedBy = null,
        string subject = "user-1",
        bool unsigned = false)
    {
        var end = expires ?? DateTime.UtcNow.AddMinutes(10);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Authority(realm),
            Audience = audience,
            Subject = new ClaimsIdentity(new[] { new Claim("sub", subject) }),
            Expires = end,
            IssuedAt = end.AddMinutes(-20),
            NotBefore = end.AddMinutes(-20),
        };

        if (!unsigned)
        {
            var keyRealm = signedBy ?? realm;
            var key = new RsaSecurityKey(_keys[keyRealm]) { KeyId = Kid(keyRealm) };
            descriptor.SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256);
        }

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        foreach (var rsa in _keys.Values)
        {
            rsa.Dispose();
        }
    }
}

public sealed class TokenCheckTests(FakeKeycloak keycloak, BehaviourBackend backend)
    : IClassFixture<FakeKeycloak>, IClassFixture<BehaviourBackend>
{
    private const string Audience = FakeKeycloak.Audience;
    private const string OtherAudience = "other-app";

    private static Dictionary<string, string?> DevAndQa(FakeKeycloak keycloak) => new()
    {
        ["Gateway:Auth:dev:Authority"] = keycloak.Authority("dev"),
        ["Gateway:Auth:dev:Audience"] = Audience,
        ["Gateway:Auth:qa:Authority"] = keycloak.Authority("qa"),
        ["Gateway:Auth:qa:Audience"] = Audience,
    };

    private static WebApplicationFactory<Program> Gateway(
        BehaviourBackend backend,
        Dictionary<string, string?> authSettings,
        bool withProtectedRoutes = true)
    {
        Dictionary<string, string?> routes = [];
        if (withProtectedRoutes)
        {
            routes["ReverseProxy:Routes:ordersDev:ClusterId"] = "backend";
            routes["ReverseProxy:Routes:ordersDev:Match:Path"] = "/orders/api/{**catch-all}";
            routes["ReverseProxy:Routes:ordersDev:Metadata:Environment"] = "dev";
            routes["ReverseProxy:Routes:ordersDev:Metadata:RequireToken"] = "true";
            routes["ReverseProxy:Routes:ordersQa:ClusterId"] = "backend";
            routes["ReverseProxy:Routes:ordersQa:Match:Path"] = "/orders/api/{**catch-all}";
            routes["ReverseProxy:Routes:ordersQa:Metadata:Environment"] = "qa";
            routes["ReverseProxy:Routes:ordersQa:Metadata:RequireToken"] = "true";
        }

        return new BehaviourGatewayFactory(backend.Address, routes).WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            foreach (var (key, value) in authSettings)
            {
                b.UseSetting(key, value ?? "");
            }
        });
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static HttpRequestMessage Request(string path, string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    [Fact]
    public async Task Valid_token_reaches_backend_with_subject_as_user_id()
    {
        using var factory = Gateway(backend, DevAndQa(keycloak));
        var client = Client(factory);
        using var request = Request("/dev/orders/api/whoami", keycloak.CreateToken("dev", Audience, subject: "alice"));
        request.Headers.Add("X-User-Id", "someone-else");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok user-id=alice", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("not-a-token")]
    [InlineData("expired")]
    [InlineData("wrong-audience")]
    [InlineData("other-realm")]
    [InlineData("other-issuer")]
    [InlineData("other-key")]
    [InlineData("unsigned")]
    public async Task Bad_tokens_are_rejected_with_a_bearer_challenge(string scenario)
    {
        using var factory = Gateway(backend, DevAndQa(keycloak));
        var client = Client(factory);
        var token = scenario switch
        {
            "none" => null,
            "not-a-token" => "not-a-token",
            "expired" => keycloak.CreateToken("dev", Audience, DateTime.UtcNow.AddMinutes(-10)),
            "wrong-audience" => keycloak.CreateToken("dev", OtherAudience),
            "other-realm" => keycloak.CreateToken("qa", Audience),
            "other-issuer" => keycloak.CreateToken("qa", Audience, signedBy: "dev"),
            "other-key" => keycloak.CreateToken("dev", Audience, signedBy: "qa"),
            "unsigned" => keycloak.CreateToken("dev", Audience, unsigned: true),
            _ => throw new InvalidOperationException(scenario),
        };
        using var request = Request("/dev/orders/api/x", token);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.StartsWith("Bearer", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task A_route_can_need_both_a_token_and_an_api_key()
    {
        var key = ApiKey.Create();
        var settings = DevAndQa(keycloak);
        settings["ReverseProxy:Routes:ordersDev:Metadata:RequireApiKey"] = "true";
        settings["Clients:mobile:Keys:0"] = ApiKey.Hash(key);
        using var factory = Gateway(backend, settings);
        var client = Client(factory);
        var token = keycloak.CreateToken("dev", Audience, subject: "alice");

        using var withoutKey = Request("/dev/orders/api/whoami", token);
        var missingKey = await client.SendAsync(withoutKey);
        Assert.Equal(HttpStatusCode.Unauthorized, missingKey.StatusCode);
        Assert.Equal("ApiKey", missingKey.Headers.WwwAuthenticate.ToString());

        using var withoutToken = Request("/dev/orders/api/whoami");
        withoutToken.Headers.Add("X-Api-Key", key);
        var missingToken = await client.SendAsync(withoutToken);
        Assert.Equal(HttpStatusCode.Unauthorized, missingToken.StatusCode);
        Assert.StartsWith("Bearer", missingToken.Headers.WwwAuthenticate.ToString());

        using var withBoth = Request("/dev/orders/api/whoami", token);
        withBoth.Headers.Add("X-Api-Key", key);
        var both = await client.SendAsync(withBoth);
        Assert.Equal(HttpStatusCode.OK, both.StatusCode);
        Assert.Equal("ok user-id=alice", await both.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Dev_and_qa_tokens_only_open_their_own_environment()
    {
        using var factory = Gateway(backend, DevAndQa(keycloak));
        var client = Client(factory);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request("/dev/orders/api/x", keycloak.CreateToken("dev", Audience)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Request("/qa/orders/api/x", keycloak.CreateToken("dev", Audience)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request("/qa/orders/api/x", keycloak.CreateToken("qa", Audience)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Request("/dev/orders/api/x", keycloak.CreateToken("qa", Audience)))).StatusCode);
    }

    [Fact]
    public async Task Shared_pair_works_for_both_environments()
    {
        using var factory = Gateway(backend, new Dictionary<string, string?>
        {
            ["Gateway:Auth:Authority"] = keycloak.Authority("dev"),
            ["Gateway:Auth:Audience"] = Audience,
        });
        var client = Client(factory);
        var token = keycloak.CreateToken("dev", Audience);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request("/dev/orders/api/x", token))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request("/qa/orders/api/x", token))).StatusCode);
    }

    [Fact]
    public async Task Environment_pair_replaces_the_shared_pair()
    {
        using var factory = Gateway(backend, new Dictionary<string, string?>
        {
            ["Gateway:Auth:Authority"] = keycloak.Authority("dev"),
            ["Gateway:Auth:Audience"] = Audience,
            ["Gateway:Auth:qa:Authority"] = keycloak.Authority("qa"),
            ["Gateway:Auth:qa:Audience"] = Audience,
        });
        var client = Client(factory);
        var devToken = keycloak.CreateToken("dev", Audience);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request("/dev/orders/api/x", devToken))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Request("/qa/orders/api/x", devToken))).StatusCode);
    }

    [Fact]
    public async Task Open_route_ignores_a_valid_token()
    {
        // The shared pair covers this route too, so the token would be accepted if it were checked.
        using var factory = Gateway(backend, new Dictionary<string, string?>
        {
            ["Gateway:Auth:Authority"] = keycloak.Authority("dev"),
            ["Gateway:Auth:Audience"] = Audience,
        });
        var client = Client(factory);

        var response = await client.SendAsync(Request("/shop/api/x", keycloak.CreateToken("dev", Audience)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok user-id=", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Open_route_does_not_wait_for_a_hanging_keycloak()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var factory = Gateway(backend, new Dictionary<string, string?>
            {
                ["Gateway:Auth:Authority"] = $"http://127.0.0.1:{port}/realms/x",
                ["Gateway:Auth:Audience"] = Audience,
            });
            var client = Client(factory);
            client.Timeout = TimeSpan.FromSeconds(5);
            // A real token: a malformed one is refused before Keycloak is asked for its keys.
            using var request = Request("/shop/api/x", keycloak.CreateToken("dev", Audience));

            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Cors_preflight_passes_without_a_token_but_other_requests_do_not()
    {
        using var factory = Gateway(backend, DevAndQa(keycloak));
        var client = Client(factory);

        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/dev/orders/api/x");
        preflight.Headers.Add("Origin", "https://app.example.test");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        var preflightResponse = await client.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.OK, preflightResponse.StatusCode);
        Assert.Equal("ok user-id=", await preflightResponse.Content.ReadAsStringAsync());

        var optionsWithoutHeaders = await client.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/dev/orders/api/x"));
        Assert.Equal(HttpStatusCode.Unauthorized, optionsWithoutHeaders.StatusCode);

        using var getWithHeaders = Request("/dev/orders/api/x");
        getWithHeaders.Headers.Add("Origin", "https://app.example.test");
        getWithHeaders.Headers.Add("Access-Control-Request-Method", "GET");
        var getResponse = await client.SendAsync(getWithHeaders);
        Assert.Equal(HttpStatusCode.Unauthorized, getResponse.StatusCode);
    }

    [Fact]
    public async Task Protected_route_without_settings_always_returns_401_and_status_page_says_so()
    {
        using var factory = Gateway(backend, new Dictionary<string, string?>());
        var client = Client(factory);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Request("/dev/orders/api/x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Request("/dev/orders/api/x", "any-token"))).StatusCode);

        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/dev/orders/api/x");
        preflight.Headers.Add("Origin", "https://app.example.test");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(preflight)).StatusCode);

        var body = await client.GetStringAsync("/gateway/status");
        Assert.Contains("required, but not set up: always 401", body);
    }

    [Fact]
    public async Task Status_page_shows_token_checks_on_and_off()
    {
        using var onFactory = Gateway(backend, DevAndQa(keycloak));
        var onBody = await Client(onFactory).GetStringAsync("/gateway/status");
        Assert.Contains("Token checks: <strong>on (2 of", onBody);
        Assert.Contains("<td class=\"ok\">required</td>", onBody);
        Assert.DoesNotContain("not set up", onBody);

        using var offFactory = Gateway(backend, new Dictionary<string, string?>(), withProtectedRoutes: false);
        var offBody = await Client(offFactory).GetStringAsync("/gateway/status");
        Assert.Contains("Token checks: <strong>off", offBody);
        Assert.Contains("<td class=\"unknown\">none</td>", offBody);
    }

    [Fact]
    public void Development_accepts_an_http_authority()
    {
        var auth = TokenAuth.From(
            Configuration(new Dictionary<string, string?>
            {
                ["Gateway:Auth:Authority"] = "http://keycloak.example.test/realms/x",
                ["Gateway:Auth:Audience"] = Audience,
            }),
            new TokenCheckEnvironment("Development"));

        Assert.True(auth.IsEnabled);
    }

    [Fact]
    public void Empty_settings_are_accepted_and_disabled()
    {
        var auth = TokenAuth.From(
            Configuration(new Dictionary<string, string?>
            {
                ["Gateway:Auth:Authority"] = "",
                ["Gateway:Auth:Audience"] = "",
            }),
            new TokenCheckEnvironment("Production"));

        Assert.False(auth.IsEnabled);
    }

    [Fact]
    public void Gateway_does_not_start_with_bad_settings()
    {
        using var factory = new BehaviourGatewayFactory(backend.Address).WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("Gateway:Auth:Authority", "https://keycloak.example.test/realms/x");
        });

        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("Gateway:Auth:Audience is missing", $"{error.Message} {error.InnerException?.Message}");
    }

    internal static IConfiguration Configuration(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
}

public sealed class TokenAuthStartupTests
{
    [Theory]
    [InlineData("authority-only", "Gateway:Auth:Audience")]
    [InlineData("audience-only", "Gateway:Auth:Authority")]
    [InlineData("qa-authority-only", "Gateway:Auth:qa:Audience")]
    [InlineData("http-production", "Gateway:Auth:Authority")]
    [InlineData("no-scheme", "Gateway:Auth:Authority")]
    public void Bad_settings_are_rejected_with_the_setting_key(string scenario, string key)
    {
        var settings = scenario switch
        {
            "authority-only" => new Dictionary<string, string?>
            {
                ["Gateway:Auth:Authority"] = "https://keycloak.example.test/realms/x",
            },
            "audience-only" => new Dictionary<string, string?>
            {
                ["Gateway:Auth:Audience"] = FakeKeycloak.Audience,
            },
            "qa-authority-only" => new Dictionary<string, string?>
            {
                ["Gateway:Auth:qa:Authority"] = "https://keycloak.example.test/realms/qa",
            },
            "http-production" => new Dictionary<string, string?>
            {
                ["Gateway:Auth:Authority"] = "http://keycloak.example.test/realms/x",
                ["Gateway:Auth:Audience"] = FakeKeycloak.Audience,
            },
            "no-scheme" => new Dictionary<string, string?>
            {
                ["Gateway:Auth:Authority"] = "keycloak.example.test/realms/x",
                ["Gateway:Auth:Audience"] = FakeKeycloak.Audience,
            },
            _ => throw new InvalidOperationException(scenario),
        };

        var error = Assert.Throws<InvalidOperationException>(
            () => TokenAuth.From(TokenCheckTests.Configuration(settings), new TokenCheckEnvironment("Production")));

        Assert.Contains(key, error.Message);
    }
}

internal sealed class TokenCheckEnvironment(string name) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = name;
    public string ApplicationName { get; set; } = "Zion.AppGateway";
    public string ContentRootPath { get; set; } = ".";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
