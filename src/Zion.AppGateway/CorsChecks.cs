using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>Finds mistakes in the CORS rules before the gateway uses them.</summary>
public static class CorsChecks
{
    private static readonly string[] KnownSettings = ["Origins", "Credentials", "ExposedHeaders"];
    internal static readonly Regex HeaderName = new(@"^[A-Za-z0-9!#$%&'*+.^_`|~-]+\z");

    /// <summary>Problems of one rule as it is written in the file.</summary>
    public static IEnumerable<string> Problems(IConfigurationSection section)
    {
        var what = $"CORS rule '{section.Key}'";
        var problems = new List<string>();
        foreach (var child in section.GetChildren())
        {
            if (!KnownSettings.Contains(child.Key, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"{what} has an unknown setting '{child.Key}'. Known settings: {string.Join(", ", KnownSettings)}.");
            }
        }

        var origins = Entries(section, "Origins", what, problems);
        if (origins is { Count: 0 })
        {
            problems.Add($"{what} has no Origins. Add the pages that may call the route, such as 'https://app.example.com'.");
        }

        foreach (var origin in origins ?? [])
        {
            if (OriginProblem(what, origin) is { } problem)
            {
                problems.Add(problem);
            }
        }

        var credentialsText = section["Credentials"];
        var credentialsValid = bool.TryParse(credentialsText, out var credentials);
        var hasStar = origins?.Contains("*", StringComparer.Ordinal) == true;
        if (hasStar && origins is { Count: > 1 })
        {
            problems.Add($"{what}: '*' allows every page, so the other origins do nothing. Use one or the other.");
        }

        if (hasStar && credentials)
        {
            problems.Add($"{what}: '*' can't be combined with Credentials, because every web page could then act as the signed-in user. Name the pages.");
        }

        if (credentialsText is not null && !credentialsValid)
        {
            problems.Add($"{what}: Credentials is '{credentialsText}'. Use 'true' or 'false'.");
        }

        foreach (var header in Entries(section, "ExposedHeaders", what, problems) ?? [])
        {
            if (header == "*" || !HeaderName.IsMatch(header))
            {
                problems.Add($"{what}: '{header}' is not a header name.");
            }
        }

        return problems;
    }

    /// <summary>Problems that show only when all rules and routes are known.</summary>
    public static IEnumerable<string> Problems(IReadOnlyList<CorsRule> rules, IReadOnlyList<RouteConfig> routes)
    {
        var names = rules.Select(rule => rule.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var route in routes)
        {
            if (CorsNameOf(route) is { } name && !names.Contains(name))
            {
                yield return $"Route '{route.RouteId}' uses the CORS rule '{name}', which doesn't exist.";
            }
        }

        var used = routes.Select(CorsNameOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules.Where(rule => !used.Contains(rule.Name)))
        {
            yield return $"CORS rule '{rule.Name}' isn't used by any route. Add \"Cors\": \"{rule.Name}\" to the Metadata of a route, or remove the rule.";
        }
    }

    private static List<string>? Entries(IConfigurationSection parent, string name, string what, List<string> problems)
    {
        var section = parent.GetSection(name);
        if (section.Value is { Length: > 0 })
        {
            problems.Add($"{what}: {name} must be a list, such as [ \"...\" ].");
            return null;
        }

        return section.GetChildren().Select(child => child.Value ?? "").ToList();
    }

    private static string? OriginProblem(string what, string value)
    {
        if (value.Contains('@'))
        {
            // The value may hold a password, so it is not shown.
            return $"{what}: an origin contains a user name or password. Remove it.";
        }

        if (value == "*")
        {
            return null;
        }

        // Browsers leave out the default port, so an origin that writes it never matches.
        if ((value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && value.EndsWith(":443", StringComparison.Ordinal))
            || (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && value.EndsWith(":80", StringComparison.Ordinal)))
        {
            return $"{what}: the origin '{value}' has the default port. Leave it out, as browsers do.";
        }

        return IsOrigin(value) ? null : FormatProblem(what, value);
    }

    /// <summary>
    /// True for exactly what a browser sends as Origin, or the same with "*." in front of a domain.
    /// Nothing else is compared, so a rule written in another way would never match.
    /// </summary>
    private static bool IsOrigin(string value)
    {
        const string anyName = "://*.";
        var sample = value.Replace(anyName, "://any.", StringComparison.Ordinal);
        return sample.All(char.IsAscii)
            && Uri.TryCreate(sample, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && string.Equals(uri.GetLeftPart(UriPartial.Authority), sample, StringComparison.OrdinalIgnoreCase)
            // "https://*.com" would allow almost every page.
            && (!value.Contains(anyName) || uri.Host.Count(c => c == '.') > 1);
    }

    private static string FormatProblem(string what, string value) =>
        $"{what}: the origin '{value}' is not a scheme, host and port, such as 'https://app.example.com' or 'https://*.example.com'. Leave out paths and a last '/'.";

    private static string? CorsNameOf(RouteConfig route) => route.Metadata?.GetValueOrDefault(GatewayConfigFilter.CorsKey);
}
