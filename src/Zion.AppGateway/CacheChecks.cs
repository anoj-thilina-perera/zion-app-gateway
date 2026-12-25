using System.Globalization;
using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>Finds mistakes in the response cache settings before the gateway uses them.</summary>
public static class CacheChecks
{
    private static readonly Regex WholeSeconds = new(@"^[1-9][0-9]{0,4}\z");

    /// <summary>Problems of one route's cache settings. Metadata names ignore case.</summary>
    public static IEnumerable<string> Problems(RouteConfig route)
    {
        var what = $"Route '{route.RouteId}'";
        var metadata = route.Metadata ?? new Dictionary<string, string>();
        var seconds = metadata.GetValueOrDefault(GatewayConfigFilter.CacheSecondsKey);
        var cached = seconds is not null;
        if (cached && (!WholeSeconds.IsMatch(seconds!) || int.Parse(seconds!, CultureInfo.InvariantCulture) > 86400))
        {
            yield return $"{what}: CacheSeconds is '{seconds}'. Use a whole number of seconds from 1 to 86400 (a day).";
        }

        if (!string.IsNullOrEmpty(route.OutputCachePolicy))
        {
            yield return $"{what} has an OutputCachePolicy, which this gateway doesn't use. Set CacheSeconds in Metadata instead.";
        }

        if (!cached)
        {
            if (RouteConventions.IsSet(route, GatewayConfigFilter.CacheIgnoreCookiesKey))
            {
                yield return $"{what} has CacheIgnoreCookies, but no CacheSeconds, so nothing is cached.";
            }

            yield break;
        }

        if (RouteConventions.IsSet(route, GatewayConfigFilter.RequireTokenKey))
        {
            yield return $"{what} has CacheSeconds and RequireToken, but an answer for one user must not go to another. Remove one of them.";
        }

        if (RouteConventions.IsSet(route, GatewayConfigFilter.RequireApiKey))
        {
            yield return $"{what} has CacheSeconds and RequireApiKey, but an answer for one client must not go to another. Remove one of them.";
        }

        if (!string.IsNullOrEmpty(route.AuthorizationPolicy))
        {
            yield return $"{what} has CacheSeconds and AuthorizationPolicy, but an answer for one user must not go to another. Remove one of them.";
        }
    }
}
