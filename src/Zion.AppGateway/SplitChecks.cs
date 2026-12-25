using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>Finds mistakes in the traffic split settings before the gateway uses them.</summary>
public static class SplitChecks
{
    private static readonly Regex WholePercent = new(@"^(0|[1-9][0-9]?|100)\z");

    /// <summary>Problems of one route's split settings. Metadata names ignore case.</summary>
    public static IEnumerable<string> Problems(RouteConfig route, IReadOnlyDictionary<string, ClusterConfig> clusters)
    {
        var what = $"Route '{route.RouteId}'";
        var metadata = route.Metadata ?? new Dictionary<string, string>();
        var splitCluster = metadata.GetValueOrDefault(GatewayConfigFilter.SplitClusterKey);
        var splitPercent = metadata.GetValueOrDefault(GatewayConfigFilter.SplitPercentKey);
        var hasCluster = !string.IsNullOrWhiteSpace(splitCluster);
        var hasPercent = splitPercent is not null;
        if (hasPercent && !WholePercent.IsMatch(splitPercent!))
        {
            yield return $"{what}: SplitPercent is '{splitPercent}'. Use a whole number from 0 to 100.";
        }

        if (hasCluster && !hasPercent)
        {
            yield return $"{what} has SplitCluster, but no SplitPercent. Set it to a whole number from 0 to 100.";
        }

        if (hasPercent && !hasCluster)
        {
            yield return $"{what} has SplitPercent, but no SplitCluster.";
        }

        if (!hasCluster)
        {
            yield break;
        }

        if (!clusters.ContainsKey(splitCluster!))
        {
            yield return $"{what} uses the SplitCluster '{splitCluster}', which doesn't exist.";
        }

        if (string.Equals(splitCluster, route.ClusterId, StringComparison.OrdinalIgnoreCase))
        {
            yield return $"{what} has the same cluster as ClusterId and SplitCluster. Name another one.";
        }

        if (metadata.ContainsKey(GatewayConfigFilter.CacheSecondsKey))
        {
            yield return $"{what} has CacheSeconds and SplitCluster, but a copy would go to users of both versions. Remove one of them.";
        }
    }
}
