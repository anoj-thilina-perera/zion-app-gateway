using System.Text.RegularExpressions;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>
/// Lets a transform name a secret instead of holding it: "Set": "{secret:ShopKey}" takes the value of the
/// setting Secrets:ShopKey. The name is free, because App Service allows no dash in the name of a setting,
/// and route names often have one.
/// </summary>
public static partial class SecretReferences
{
    public const string Section = "Secrets";

    private const string Start = "{secret:";

    /// <summary>What App Service leaves as the value when it can't read the secret.</summary>
    private const string KeyVaultReference = "@Microsoft.KeyVault(";

    /// <summary>The values themselves are never part of a problem.</summary>
    public static IEnumerable<string> Problems(IConfiguration configuration)
    {
        foreach (var (key, value) in configuration.AsEnumerable().OrderBy(setting => setting.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (value is null
                || !value.Contains(Start, StringComparison.OrdinalIgnoreCase)
                || !RoutePartPattern().IsMatch(key))
            {
                continue;
            }

            if (!TransformValuePattern().IsMatch(key))
            {
                yield return $"{key} names a secret. That works only in Set and Append of a transform.";
            }
            else if (WithoutReferences(value).Contains(Start, StringComparison.OrdinalIgnoreCase))
            {
                yield return $"{key} names a secret in a wrong way. Write it like {{secret:ShopKey}}, with only letters, digits and '_' in the name.";
            }
            else
            {
                foreach (var name in ReferencePattern().Matches(value).Select(match => match.Groups[1].Value).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (ValueProblem(name, configuration[$"{Section}:{name}"]) is { } problem)
                    {
                        yield return $"{key} uses the secret '{name}', but {problem}";
                    }
                }
            }
        }
    }

    /// <summary>The route with the real values. Only for a configuration without problems.</summary>
    public static RouteConfig Resolve(RouteConfig route, IConfiguration configuration) =>
        route.Transforms is not { } transforms || !transforms.Any(transform => transform.Values.Any(ReferencePattern().IsMatch))
            ? route
            : route with
            {
                Transforms = [.. transforms.Select(transform => transform.ToDictionary(
                    pair => pair.Key,
                    pair => ReferencePattern().Replace(pair.Value, match => configuration[$"{Section}:{match.Groups[1].Value}"] ?? ""),
                    StringComparer.OrdinalIgnoreCase))],
            };

    public static string WithoutReferences(string text) => ReferencePattern().Replace(text, "");

    private static string? ValueProblem(string name, string? value) =>
        string.IsNullOrWhiteSpace(value) ? $"it has no value. Add the app setting {Section}__{name}."
        : value.StartsWith(KeyVaultReference, StringComparison.OrdinalIgnoreCase) ? "App Service can't read it from the Key Vault. Check the address of the secret and the app's right to read it."
        : value.Any(char.IsControl) ? "its value has a line break or another control character. Save it again without one."
        : null;

    [GeneratedRegex(@"\{secret:([A-Za-z0-9]+(?:_[A-Za-z0-9]+)*)\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReferencePattern();

    [GeneratedRegex(@"^(ReverseProxy|Redirects|Clients|Cors|Mocks):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RoutePartPattern();

    [GeneratedRegex(@"^ReverseProxy:Routes:[^:]+:Transforms:\d+:(Set|Append)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TransformValuePattern();
}
