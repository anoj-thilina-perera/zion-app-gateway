using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing.Template;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>Finds mistakes in the redirect rules before the gateway uses them.</summary>
public sealed class RedirectChecks
{
    private static readonly string[] KnownSettings = ["Environment", "Path", "Target", "Status", "KeepQuery"];
    private static readonly string[] Statuses = ["301", "302", "307", "308"];
    private static readonly Regex OneCatchAll = new(@"^[^*{}]*(?:/\{\*\*catch-all\})?$", RegexOptions.IgnoreCase);
    private static readonly Regex TargetParts = new(@"^(?:[^:/?#]+://)?(?<Host>[^/?#]*)(?<Path>[^?#]*)");

    private IReadOnlyList<string> Hosts { get; init; } = [];
    private IReadOnlyList<string> Wildcards { get; init; } = [];
    private IReadOnlyList<IPAddress> Addresses { get; init; } = [];

    /// <summary>Reads Gateway:AllowedRedirectHosts. Throws when an entry is wrong.</summary>
    public static RedirectChecks From(IConfiguration configuration)
    {
        var section = configuration.GetSection("Gateway:AllowedRedirectHosts");
        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            throw new InvalidOperationException(
                "Gateway:AllowedRedirectHosts must be a list. As an environment variable, name it Gateway__AllowedRedirectHosts__0.");
        }

        var entries = (section.Get<string[]>() ?? []).Select(entry => entry?.Trim() ?? "").Where(entry => entry.Length > 0);
        List<string> hosts = [], wildcards = [];
        List<IPAddress> addresses = [];
        foreach (var entry in entries)
        {
            if (IPAddress.TryParse(entry, out var address))
            {
                addresses.Add(address);
            }
            else if (entry.StartsWith("*.", StringComparison.Ordinal))
            {
                wildcards.Add(BackendAllowlist.TryNormalizeHost(entry[2..], out var suffix) ? suffix : throw InvalidEntry(entry));
            }
            else
            {
                hosts.Add(BackendAllowlist.TryNormalizeHost(entry, out var host) ? host : throw InvalidEntry(entry));
            }
        }

        return new RedirectChecks
        {
            Hosts = hosts,
            Wildcards = wildcards,
            Addresses = addresses,
        };
    }

    /// <summary>Problems of one rule as it is written in the file.</summary>
    public IEnumerable<string> Problems(IConfigurationSection section)
    {
        var what = $"Redirect '{section.Key}'";
        foreach (var child in section.GetChildren())
        {
            if (!KnownSettings.Contains(child.Key, StringComparer.OrdinalIgnoreCase))
            {
                yield return $"{what} has an unknown setting '{child.Key}'. Known settings: {string.Join(", ", KnownSettings)}.";
            }
        }

        var path = section["Path"];
        var target = section["Target"];
        if (string.IsNullOrWhiteSpace(path))
        {
            yield return $"{what} has no Path.";
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            yield return $"{what} has no Target.";
        }

        if (!string.IsNullOrWhiteSpace(path) && PathProblem(path) is { } pathProblem)
        {
            yield return $"{what}: {pathProblem}";
        }

        if (section["Environment"] is { } environment && !Regex.IsMatch(environment, @"^[A-Za-z0-9][A-Za-z0-9_-]*\z"))
        {
            yield return $"{what}: Environment is '{environment}'. Use one word, such as 'dev'.";
        }

        if (section["Status"] is { } status && !Statuses.Contains(status, StringComparer.Ordinal))
        {
            yield return $"{what}: Status is '{status}'. Use 301, 302, 307 or 308.";
        }

        if (section["KeepQuery"] is { } keepQuery && !bool.TryParse(keepQuery, out _))
        {
            yield return $"{what}: KeepQuery is '{keepQuery}'. Use 'true' or 'false'.";
        }

        if (!string.IsNullOrWhiteSpace(target) && TargetProblem(what, target, path ?? "") is { } targetProblem)
        {
            yield return targetProblem;
        }
    }

    private static string? PathProblem(string path)
    {
        if (!path.StartsWith('/'))
        {
            return $"the path '{path}' must start with '/'.";
        }

        if (path.IndexOfAny(['?', '#']) >= 0)
        {
            return $"the path '{path}' must not contain '?' or '#'.";
        }

        if (!OneCatchAll.IsMatch(path))
        {
            return $"the path '{path}' can only have '{{**catch-all}}', and only at the end, after a '/'.";
        }

        return null;
    }

    private string? TargetProblem(string what, string target, string path)
    {
        // A header can't carry other characters, and browsers read '\' as '/'.
        if (target.Any(c => c < '!' || c > '~' || c == '\\'))
        {
            return $"{what}: the target has a space or another character that a web address can't have. Write it encoded, such as %20.";
        }

        var isPath = target.StartsWith('/') && !target.StartsWith("//", StringComparison.Ordinal);
        Uri? uri = null;
        var isAbsolute = !isPath
            && Uri.TryCreate(target, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.Host.Length > 0;
        if (!isPath && (isAbsolute ? uri!.UserInfo.Length > 0 : target.Contains('@')))
        {
            // Not shown, because these messages end up in the log.
            return $"{what}: the target contains a user name or password. Remove it.";
        }

        if (!isPath && !isAbsolute)
        {
            return $"{what}: the target '{target}' is not a path such as '/shop/app/' or a full address such as 'https://www.example.com/'.";
        }

        // In the query, a visitor could use the rest of the path to add parameters.
        var parts = TargetParts.Match(target);
        if (parts.Groups["Host"].Value.IndexOfAny(['*', '{', '}']) >= 0
            || !OneCatchAll.IsMatch(parts.Groups["Path"].Value)
            || target[parts.Length..].IndexOfAny(['{', '}']) >= 0)
        {
            return $"{what}: the target '{target}' can only have '{{**catch-all}}', and only at the end of its path, after a '/'.";
        }

        var hasCatchAll = target.Contains("{**catch-all}", StringComparison.OrdinalIgnoreCase);
        if (hasCatchAll && !path.Contains("{**catch-all}", StringComparison.OrdinalIgnoreCase))
        {
            return $"{what}: the target has '{{**catch-all}}', but the path doesn't.";
        }

        if (isAbsolute && !IsAllowed(uri!))
        {
            return $"{what}: '{uri!.Host}' is not in Gateway:AllowedRedirectHosts.";
        }

        return null;
    }

    private bool IsAllowed(Uri uri)
    {
        var host = BackendAllowlist.NormalizeHost(uri.Host);
        if (IPAddress.TryParse(host, out var address))
        {
            return Addresses.Any(entry => entry.Equals(address));
        }

        return Hosts.Contains(host)
            || Wildcards.Any(suffix => host.EndsWith("." + suffix, StringComparison.Ordinal));
    }

    /// <summary>Redirects on this gateway that come back to where they started. A browser gives up on those.</summary>
    /// <param name="routes">The routes after the filters, with valid paths, like the redirects.</param>
    public static IEnumerable<string> LoopProblems(IEnumerable<RouteConfig> routes, IReadOnlyList<RedirectRule> redirects)
    {
        var answers = routes
            .Select(route => new Answer(route.Match.Path, route.Match.Hosts, route.Order ?? 0, null))
            .Concat(redirects.Select(rule => new Answer(rule.Path, rule.Host is null ? null : [rule.Host], 0, rule)))
            .ToList();
        foreach (var start in redirects)
        {
            // In host mode dev and QA use the same paths, so only what answers this host counts.
            var sameHost = answers
                .Where(answer => !answer.HasHost || answer.Hosts!.Contains(start.Host, StringComparer.OrdinalIgnoreCase))
                .ToList();
            var visited = new HashSet<RedirectRule>();
            for (var next = Next(start, sameHost); next is not null && visited.Add(next);)
            {
                next = Next(next, sameHost);
            }

            if (visited.Contains(start))
            {
                yield return $"Redirect '{start.Id}' leads back to itself.";
            }
        }
    }

    /// <summary>The redirect that answers the target of this one, or null when a route or another site does.</summary>
    private static RedirectRule? Next(RedirectRule rule, IEnumerable<Answer> answers)
    {
        if (!rule.Target.StartsWith('/'))
        {
            return null;
        }

        var target = TargetParts.Match(rule.Target).Groups["Path"].Value;
        if (target.EndsWith(RouteConventions.CatchAllSuffix, StringComparison.OrdinalIgnoreCase))
        {
            target = target[..^RouteConventions.CatchAllSuffix.Length];
        }

        // The same order as in ASP.NET Core: the most exact path first, then the one that names a host.
        var path = PathString.FromUriComponent(target);
        return answers
            .Where(answer => answer.Matches(path))
            .OrderBy(answer => answer.Order)
            .ThenBy(answer => answer.Precedence)
            .ThenByDescending(answer => answer.HasHost)
            .FirstOrDefault()?.Redirect;
    }

    /// <summary>A route or, when Redirect is set, a redirect rule that can answer a request.</summary>
    private sealed class Answer(string? path, IReadOnlyList<string>? hosts, int order, RedirectRule? redirect)
    {
        private readonly RouteTemplate _template = TemplateParser.Parse(path ?? RouteConventions.CatchAllSuffix);

        public IReadOnlyList<string>? Hosts => hosts;

        public bool HasHost => hosts is { Count: > 0 };

        public int Order => order;

        public decimal Precedence => _template.ToRoutePattern().InboundPrecedence;

        public RedirectRule? Redirect => redirect;

        public bool Matches(PathString path) => new TemplateMatcher(_template, []).TryMatch(path, []);
    }

    private static InvalidOperationException InvalidEntry(string entry) =>
        new($"Gateway:AllowedRedirectHosts entry '{entry}' is not a host name, '*.domain' or IP address. Leave out https://, ports and paths.");
}
