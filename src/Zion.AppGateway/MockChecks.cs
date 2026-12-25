using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>Finds mistakes in the mock responses before the gateway uses them.</summary>
public static class MockChecks
{
    private static readonly string[] KnownSettings = ["Status", "Headers", "Body"];
    private static readonly string[] GatewayHeaders =
    [
        "Connection", "Content-Length", "Keep-Alive", "Transfer-Encoding", "Upgrade", MockResponse.NameHeader,
    ];

    private static readonly Regex MockName = new(@"^[A-Za-z0-9._-]{1,64}\z");
    private static readonly Regex Status = new(@"^[245][0-9]{2}\z");

    /// <summary>Problems of one mock response as it is written in the file.</summary>
    public static IEnumerable<string> Problems(IConfigurationSection section)
    {
        var what = $"Mock '{section.Key}'";
        var problems = new List<string>();
        foreach (var child in section.GetChildren())
        {
            if (!KnownSettings.Contains(child.Key, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"{what} has an unknown setting '{child.Key}'. Known settings: {string.Join(", ", KnownSettings)}.");
            }
        }

        if (section.Value is { Length: > 0 })
        {
            problems.Add($"{what} must be an object, such as {{ \"Status\": \"503\", \"Body\": \"...\" }}.");
        }

        // The name is sent in a header.
        if (!MockName.IsMatch(section.Key))
        {
            problems.Add($"{what}: use only letters, digits, '.', '_' and '-' in the name, at most 64.");
        }

        var status = section["Status"];
        if (status is not null && !Status.IsMatch(status))
        {
            problems.Add($"{what}: Status is '{status}'. Use 200 to 299 or 400 to 599. For a redirect, add a redirect rule.");
        }

        var headers = section.GetSection("Headers");
        if (headers.Value is { Length: > 0 })
        {
            problems.Add($"{what}: Headers must be names and values, such as {{ \"X-Total-Count\": \"2\" }}.");
        }
        else
        {
            foreach (var header in headers.GetChildren())
            {
                if (HeaderProblem(what, header) is { } problem)
                {
                    problems.Add(problem);
                }
            }
        }

        var body = section.GetSection("Body");
        if (body.GetChildren().Any())
        {
            problems.Add($"{what}: Body can be JSON only in {string.Join(" or ", RouteFiles.Names)}. Write it as a text here.");
        }
        else if (status is "204" or "205" && body.Value is { Length: > 0 })
        {
            problems.Add($"{what}: an answer with status {status} can't have a Body. Remove it, or use another status.");
        }

        return problems;
    }

    /// <summary>Problems that show only when all mock responses and routes are known.</summary>
    public static IEnumerable<string> Problems(IReadOnlyList<MockResponse> mocks, IReadOnlyList<RouteConfig> routes)
    {
        var names = mocks.Select(mock => mock.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var route in routes)
        {
            if (route.Metadata?.GetValueOrDefault(GatewayConfigFilter.MockKey) is { } name && !names.Contains(name))
            {
                yield return $"Route '{route.RouteId}' uses the mock '{name}', which doesn't exist.";
            }
        }
    }

    private static string? HeaderProblem(string what, IConfigurationSection header)
    {
        var name = header.Key;
        if (!CorsChecks.HeaderName.IsMatch(name))
        {
            return $"{what}: '{name}' is not a header name.";
        }

        if (GatewayHeaders.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return $"{what}: the gateway sets the header '{name}' itself. Remove it.";
        }

        if (name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase))
        {
            return $"{what}: remove the header '{name}' and add a CORS rule to the route instead.";
        }

        if (header.GetChildren().Any())
        {
            return $"{what}: the header '{name}' must be a single text.";
        }

        // Kestrel refuses a response with such a header on every request.
        if ((header.Value ?? "").Any(c => c < ' ' || c > '~'))
        {
            return $"{what}: the header '{name}' has a character that can't be sent, such as a line break or 'é'. Use plain ASCII.";
        }

        return null;
    }
}
