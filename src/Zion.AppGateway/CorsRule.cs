using Microsoft.AspNetCore.Cors.Infrastructure;

namespace Zion.AppGateway;

/// <summary>
/// One entry of "Cors" in a route file: which web pages may call the routes with Metadata "Cors"
/// set to its name. Without it, a browser lets only pages on the gateway's own address do that.
/// </summary>
public sealed record CorsRule(
    string Name,
    IReadOnlyList<string> Origins,
    bool Credentials,
    IReadOnlyList<string> ExposedHeaders)
{
    // Without these a page can't see why the gateway refused a request, or how long to wait.
    private static readonly string[] AlwaysExposed = ["Retry-After", "WWW-Authenticate"];

    public static CorsRule From(IConfigurationSection section) => new(
        section.Key,
        section.GetSection("Origins").Get<string[]>() ?? [],
        section.GetValue("Credentials", false),
        section.GetSection("ExposedHeaders").Get<string[]>() ?? []);

    public CorsPolicy ToPolicy()
    {
        var policy = new CorsPolicyBuilder()
            .WithOrigins([.. Origins])
            .SetIsOriginAllowedToAllowWildcardSubdomains()
            .AllowAnyMethod()
            .AllowAnyHeader()
            .WithExposedHeaders([.. AlwaysExposed.Union(ExposedHeaders, StringComparer.OrdinalIgnoreCase)])
            // Without a time, browsers ask again after 5 seconds, so most calls would take two requests.
            .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
        return (Credentials ? policy.AllowCredentials() : policy).Build();
    }
}
