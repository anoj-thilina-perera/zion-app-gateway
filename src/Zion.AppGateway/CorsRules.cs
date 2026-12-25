using Microsoft.AspNetCore.Cors.Infrastructure;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>The CORS rules in use. ASP.NET Core asks here for the policy of a route.</summary>
public sealed class CorsRules : ICorsPolicyProvider
{
    /// <summary>The CorsPolicy of every route with Metadata "Cors". Which rule it is comes from the route.</summary>
    public const string PolicyName = "gateway-cors";

    private volatile IReadOnlyDictionary<string, CorsPolicy> _policies =
        new Dictionary<string, CorsPolicy>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Replaces all rules.</summary>
    public void Use(IReadOnlyList<CorsRule> rules)
    {
        var policies = new Dictionary<string, CorsPolicy>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
        {
            policies[rule.Name] = rule.ToPolicy();
        }

        // One swap, so another thread never sees half of a change.
        _policies = policies;
    }

    public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName)
    {
        if (policyName != PolicyName)
        {
            return Task.FromResult<CorsPolicy?>(null);
        }

        var route = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config;
        if (route is null)
        {
            // YARP asks once without a request whether the policy exists.
            return Task.FromResult<CorsPolicy?>(new CorsPolicy());
        }

        var name = route.Metadata?.GetValueOrDefault(GatewayConfigFilter.CorsKey);
        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.FromResult<CorsPolicy?>(null);
        }

        return Task.FromResult(_policies.GetValueOrDefault(name));
    }
}
