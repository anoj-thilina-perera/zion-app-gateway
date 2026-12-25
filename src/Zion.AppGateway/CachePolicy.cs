using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Net.Http.Headers;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>
/// Decides which answers of a route with Metadata "CacheSeconds" are kept in memory and given to
/// later requests for the same address. When in doubt it keeps nothing, because a wrong copy could
/// show one user the data of another.
/// </summary>
public sealed class CachePolicy(CheckedConfigProvider configuration) : IOutputCachePolicy
{
    /// <summary>In HttpContext.Items when the answer came from the cache.</summary>
    public static readonly object HitItem = new();

    // An answer can depend on these. Requests with other values get their own copy.
    private static readonly string[] KeyHeaders =
    [
        HeaderNames.Accept, HeaderNames.AcceptEncoding, HeaderNames.AcceptLanguage, HeaderNames.Origin,
    ];

    // The answer to such a request is meant for one user, or it is only a part.
    private static readonly string[] BypassHeaders =
    [
        HeaderNames.Authorization, "X-Api-Key", HeaderNames.Range, HeaderNames.Upgrade,
    ];

    // The cookie of a split route is sent to the other routes too, and says nothing about the user.
    private static readonly Regex GroupCookieOnly = new($@"^{SplitMiddleware.GroupCookie}=[0-9]{{1,2}}\z");

    /// <summary>How long the route's answers are kept, or null when it has no cache.</summary>
    public static int? SecondsOf(RouteConfig? route) =>
        int.TryParse(route?.Metadata?.GetValueOrDefault(GatewayConfigFilter.CacheSecondsKey), out var seconds) ? seconds : null;

    public ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        var http = context.HttpContext;
        var route = http.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config;
        if (SecondsOf(route) is not { } seconds || !MayUseCache(http, route!))
        {
            return ValueTask.CompletedTask;
        }

        context.EnableOutputCaching = true;
        context.AllowCacheLookup = true;
        context.AllowCacheStorage = true;

        // With locking, everyone else would wait for a first answer that never ends or that can't be kept.
        context.AllowLocking = false;
        context.ResponseExpirationTimeSpan = TimeSpan.FromSeconds(seconds);
        context.CacheVaryByRules.HeaderNames = KeyHeaders;

        // As written, because the built-in rule ignores the order of equal names and their case, and a backend may not.
        context.CacheVaryByRules.VaryByValues["query"] = http.Request.QueryString.Value ?? "";

        // A changed configuration starts with an empty cache.
        context.CacheVaryByRules.VaryByValues["configuration"] = configuration.State.InUseSince.UtcTicks.ToString();
        return ValueTask.CompletedTask;
    }

    /// <summary>Runs when the backend's headers are here and the body isn't, the last moment to change how long it is kept.</summary>
    public static void OnBackendHeaders(HttpContext http)
    {
        if (http.Features.Get<IOutputCacheFeature>()?.Context is not { AllowCacheStorage: true } context)
        {
            return;
        }

        var headers = http.Response.Headers;
        CacheControlHeaderValue? control = null;
        var isReadable = headers.CacheControl.Count == 0
            || CacheControlHeaderValue.TryParse(headers.CacheControl.ToString(), out control);
        var backendLimit = control?.SharedMaxAge ?? control?.MaxAge;

        context.AllowCacheStorage = http.Response.StatusCode == StatusCodes.Status200OK
            && headers.SetCookie.Count == 0
            && isReadable
            && control is not ({ NoStore: true } or { NoCache: true } or { Private: true })
            && backendLimit != TimeSpan.Zero
            && headers.GetCommaSeparatedValues(HeaderNames.Vary).All(name => KeyHeaders.Contains(name, StringComparer.OrdinalIgnoreCase))
            && !headers.ContentType.ToString().StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);
        if (backendLimit < context.ResponseExpirationTimeSpan)
        {
            context.ResponseExpirationTimeSpan = backendLimit;
        }
    }

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        context.HttpContext.Items[HitItem] = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        // The connection broke in the middle, so this is only the first part of the answer.
        if (context.HttpContext.Features.Get<IForwarderErrorFeature>() is not null)
        {
            context.AllowCacheStorage = false;
        }

        return ValueTask.CompletedTask;
    }

    private static bool MayUseCache(HttpContext http, RouteConfig route)
    {
        var headers = http.Request.Headers;
        return HttpMethods.IsGet(http.Request.Method)
            && http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true
            && !BypassHeaders.Any(headers.ContainsKey)
            && (headers.Cookie.Count == 0
                || GroupCookieOnly.IsMatch(headers.Cookie.ToString())
                || RouteConventions.IsSet(route, GatewayConfigFilter.CacheIgnoreCookiesKey));
    }
}
