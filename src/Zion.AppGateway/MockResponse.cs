using System.Text;
using System.Text.Json;

namespace Zion.AppGateway;

/// <summary>
/// One entry of "Mocks" in a route file: a fixed answer that a route with Metadata "Mock" set to
/// its name gives instead of calling a backend.
/// </summary>
public sealed record MockResponse(string Name, int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    /// <summary>On every mock response, so nobody takes it for the answer of a backend.</summary>
    public const string NameHeader = "X-Gateway-Mock";

    public static MockResponse From(IConfigurationSection section)
    {
        var body = section["Body"] ?? "";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [NameHeader] = section.Key,
            // Otherwise a browser could show the mock response after the mock is gone.
            ["Cache-Control"] = "no-store",
        };
        if (body.Length > 0)
        {
            headers["Content-Type"] = IsJson(body) ? "application/json" : "text/plain; charset=utf-8";
        }

        foreach (var header in section.GetSection("Headers").GetChildren())
        {
            headers[header.Key] = header.Value ?? "";
        }

        return new MockResponse(
            section.Key,
            section.GetValue("Status", StatusCodes.Status200OK),
            headers,
            Encoding.UTF8.GetBytes(body));
    }

    private static bool IsJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
