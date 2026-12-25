using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>
/// Token checks for routes with Metadata "RequireToken": "true".
/// <list type="bullet">
/// <item>Gateway:Auth:Authority (the sign-in service, for example Entra ID) and Gateway:Auth:Audience apply to every route.</item>
/// <item>Gateway:Auth:{env}:Authority and Gateway:Auth:{env}:Audience replace them for one environment,
/// so a dev token can't open QA.</item>
/// <item>Wrong settings stop the gateway at startup instead of failing requests later.</item>
/// <item>All other routes ignore tokens, so they keep working when the sign-in service hangs.</item>
/// </list>
/// </summary>
public sealed class TokenAuth
{
    /// <summary>Authorization policy applied to routes with Metadata "RequireToken": "true".</summary>
    public const string PolicyName = "gateway-token";

    private const string DefaultScheme = "gateway-policy";
    private const string IgnoringScheme = "gateway-ignore-token";

    private readonly Pair? _shared;
    private readonly IReadOnlyDictionary<string, Pair> _environments;
    private readonly bool _isDevelopment;

    private TokenAuth(Pair? shared, IReadOnlyDictionary<string, Pair> environments, bool isDevelopment)
    {
        _shared = shared;
        _environments = environments;
        _isDevelopment = isDevelopment;
    }

    public bool IsEnabled => _shared is not null || _environments.Count > 0;

    public bool IsSetUpFor(RouteConfig route) => PairFor(route) is not null;

    public static TokenAuth From(IConfiguration configuration, IHostEnvironment environment)
    {
        var shared = ReadPair(configuration, environment, "Gateway:Auth", "gateway-token-shared");

        var environments = new Dictionary<string, Pair>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in configuration.GetSection("Gateway:Auth").GetChildren())
        {
            if (!child.GetChildren().Any())
            {
                continue;
            }

            var prefix = $"Gateway:Auth:{child.Key}";
            var pair = ReadPair(configuration, environment, prefix, $"gateway-token-env:{child.Key}");
            if (pair is not null)
            {
                environments[child.Key] = pair;
            }
        }

        return new TokenAuth(shared, environments, environment.IsDevelopment());
    }

    public void AddTo(IServiceCollection services)
    {
        var authentication = services.AddAuthentication(DefaultScheme);

        foreach (var pair in AllPairs())
        {
            authentication.AddJwtBearer(pair.Scheme, options =>
            {
                options.Authority = pair.Authority;
                options.Audience = pair.Audience;
                options.MapInboundClaims = false;
                options.RequireHttpsMetadata = !_isDevelopment;
                // A sign-in service that hangs should not hold requests for the 60 second default.
                options.BackchannelTimeout = TimeSpan.FromSeconds(10);
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                };
            });
        }

        // Accepts nothing without contacting an identity provider, so a protected route with no
        // settings still answers 401 and open routes never depend on the sign-in service.
        authentication.AddJwtBearer(IgnoringScheme, options =>
        {
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    context.NoResult();
                    return Task.CompletedTask;
                },
            };
        });

        authentication.AddPolicyScheme(DefaultScheme, null, options =>
        {
            options.ForwardDefaultSelector = context =>
            {
                var route = RouteOf(context);
                if (route is not null && route.AuthorizationPolicy == PolicyName && PairFor(route) is { } pair)
                {
                    return pair.Scheme;
                }

                return IgnoringScheme;
            };
        });

        services.AddAuthorization(options =>
        {
            options.AddPolicy(PolicyName, policy => policy.RequireAssertion(context =>
            {
                if (context.User.Identity?.IsAuthenticated == true)
                {
                    return true;
                }

                // Browsers never send a token with a preflight, so the backend answers it.
                return context.Resource is HttpContext http
                    && RouteOf(http) is { } route
                    && IsSetUpFor(route)
                    && IsPreflight(http.Request);
            }));
        });

        services.AddSingleton(this);
    }

    /// <summary>A browser preflight: OPTIONS with the CORS request headers. It carries no token or key.</summary>
    internal static bool IsPreflight(HttpRequest request) =>
        HttpMethods.IsOptions(request.Method)
        && request.Headers.ContainsKey("Origin")
        && request.Headers.ContainsKey("Access-Control-Request-Method");

    private static RouteConfig? RouteOf(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config;

    private IEnumerable<Pair> AllPairs()
    {
        if (_shared is not null)
        {
            yield return _shared;
        }

        foreach (var pair in _environments.Values)
        {
            yield return pair;
        }
    }

    private Pair? PairFor(RouteConfig route)
    {
        var routeEnvironment = route.Metadata?.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey);
        if (!string.IsNullOrWhiteSpace(routeEnvironment)
            && _environments.TryGetValue(routeEnvironment, out var own))
        {
            return own;
        }

        return _shared;
    }

    private static Pair? ReadPair(IConfiguration configuration, IHostEnvironment environment, string prefix, string scheme)
    {
        var authority = configuration[$"{prefix}:Authority"];
        var audience = configuration[$"{prefix}:Audience"];
        var hasAuthority = !string.IsNullOrWhiteSpace(authority);
        var hasAudience = !string.IsNullOrWhiteSpace(audience);

        if (!hasAuthority && !hasAudience)
        {
            return null;
        }

        if (hasAuthority != hasAudience)
        {
            var missing = hasAuthority ? "Audience" : "Authority";
            var present = hasAuthority ? "Authority" : "Audience";
            var message = $"{prefix}:{missing} is missing. Set it together with {prefix}:{present}, or remove both.";
            if (missing == "Audience")
            {
                message += " Without it, tokens meant for other apps would be accepted.";
            }

            throw new InvalidOperationException(message);
        }

        var value = authority!.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException(
                $"{prefix}:Authority must be an https:// address, but is '{value}'.");
        }

        if (uri.Scheme == Uri.UriSchemeHttps
            || (uri.Scheme == Uri.UriSchemeHttp && environment.IsDevelopment()))
        {
            return new Pair(scheme, value, audience!.Trim());
        }

        var note = uri.Scheme == Uri.UriSchemeHttp
            ? " http:// is allowed only in Development."
            : "";
        throw new InvalidOperationException(
            $"{prefix}:Authority must be an https:// address, but is '{value}'.{note}");
    }

    private sealed record Pair(string Scheme, string Authority, string Audience);
}
