using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>
/// One entry of "Clients" in a route file: an app or partner that calls routes with Metadata
/// "RequireApiKey": "true", which of them it may use, and how often.
/// </summary>
public sealed record ApiClient(
    string Name,
    string? Environment,
    IReadOnlyList<string> Routes,
    IReadOnlyList<string> KeyHashes,
    int? RequestsPerMinute,
    int? RequestsPerDay)
{
    public static ApiClient From(IConfigurationSection section) => new(
        section.Key,
        string.IsNullOrWhiteSpace(section["Environment"]) ? null : section["Environment"],
        section.GetSection("Routes").Get<string[]>() ?? [],
        section.GetSection("Keys").Get<string[]>() ?? [],
        section.GetValue<int?>("RequestsPerMinute"),
        section.GetValue<int?>("RequestsPerDay"));

    /// <summary>Without Environment or Routes the client may use every route that needs a key.</summary>
    public bool MayUse(RouteConfig route) =>
        (Environment is null || string.Equals(
            Environment,
            route.Metadata?.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey),
            StringComparison.OrdinalIgnoreCase))
        && (Routes.Count == 0 || Routes.Contains(route.RouteId, StringComparer.OrdinalIgnoreCase));
}
