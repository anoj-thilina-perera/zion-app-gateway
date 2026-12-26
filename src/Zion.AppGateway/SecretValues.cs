using System.Runtime.InteropServices;
using System.Text.Json;

namespace Zion.AppGateway;

/// <summary>
/// Takes values that may be secrets out of a route file, for a backup. It goes by names and by how a value
/// looks, so it can miss a secret, and it takes out some harmless values too.
/// </summary>
public static class SecretValues
{
    /// <summary>A configuration that has this text can't be used, see <see cref="ConfigChecks"/>.</summary>
    public const string Placeholder = "[removed from the backup]";

    private const int TokenLength = 20;

    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static readonly string[] SecretNames =
        ["password", "passwd", "secret", "token", "credential", "connectionstring", "apikey", "accesskey", "privatekey", "accountkey"];

    /// <summary>In a transform, these properties name what Set or Append gives a value to.</summary>
    private static readonly string[] Receivers = ["RequestHeader", "ResponseHeader", "ResponseTrailer", "QueryValueParameter"];

    private static readonly string[] SecretReceivers =
        ["authorization", "cookie", "token", "secret", "password", "credential", "key", "signature", "session"];

    private static readonly string[] ShortSecretReceivers = ["code", "sig", "auth"];

    /// <summary>Everything else stays byte for byte, also comments. The places are configuration keys, in the order of the file.</summary>
    /// <exception cref="JsonException">It isn't valid JSON.</exception>
    public static (byte[] Text, IReadOnlyList<string> Places) Remove(byte[] json)
    {
        using var document = JsonDocument.Parse(json.AsMemory(json.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0), Options);
        var text = new List<byte>();
        var places = new List<string>();
        var copied = 0;
        foreach (var (place, value) in Secrets(document.RootElement, "", "", isTransform: false))
        {
            var raw = JsonMarshal.GetRawUtf8Value(value);
            ((ReadOnlySpan<byte>)json).Overlaps(raw, out var start);
            text.AddRange(json.AsSpan(copied, start - copied));
            text.AddRange(JsonSerializer.SerializeToUtf8Bytes(Placeholder));
            copied = start + raw.Length;
            places.Add(place);
        }

        text.AddRange(json.AsSpan(copied));
        return ([.. text], places);
    }

    /// <param name="name">The name of the property that has this element. The items of a list share it.</param>
    /// <param name="isTransform">Whether the element is an item of Transforms.</param>
    private static IEnumerable<(string Place, JsonElement Value)> Secrets(JsonElement element, string place, string name, bool isTransform)
    {
        IEnumerable<(string Key, string Name, JsonElement Value)> children = element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().Select(property => (property.Name, property.Name, property.Value)),
            JsonValueKind.Array => element.EnumerateArray().Select((item, index) => (index.ToString(), name, item)),
            _ => [],
        };
        var isTransforms = element.ValueKind == JsonValueKind.Array && Same(name, "Transforms");
        foreach (var child in children)
        {
            var childPlace = place.Length == 0 ? child.Key : $"{place}:{child.Key}";
            if (IsSecret(child.Name, child.Value, isTransform ? element : null))
            {
                yield return (childPlace, child.Value);
            }

            foreach (var found in Secrets(child.Value, childPlace, child.Name, isTransforms))
            {
                yield return found;
            }
        }
    }

    private static bool IsSecret(string name, JsonElement value, JsonElement? transform)
    {
        if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
        {
            return false;
        }

        var text = value.ToString();
        if (text.Length == 0 || bool.TryParse(text, out _))
        {
            return false;
        }

        // A reference holds no secret, but there may be one next to it.
        text = SecretReferences.WithoutReferences(text);
        if (text.Trim() is "" or "Bearer" or "Basic")
        {
            return false;
        }

        return text == Placeholder
            || HasSecretName(name)
            || (Uri.TryCreate(text, UriKind.Absolute, out var address) && address.UserInfo.Length > 0)
            || (transform is { } item
                && (Same(name, "Set") || Same(name, "Append"))
                && (GoesToSecret(item) || LooksLikeToken(text)));
    }

    /// <summary>Also "api-key" and "API_KEY".</summary>
    private static bool HasSecretName(string name)
    {
        var letters = string.Concat(name.Where(char.IsLetter));
        return SecretNames.Any(secret => letters.Contains(secret, StringComparison.OrdinalIgnoreCase));
    }

    private static bool GoesToSecret(JsonElement transform) =>
        transform.EnumerateObject()
            .Where(property => Receivers.Any(receiver => Same(property.Name, receiver)))
            .Select(property => property.Value.ToString())
            .Any(receiver => ShortSecretReceivers.Any(secret => Same(receiver, secret))
                || SecretReceivers.Any(secret => receiver.Contains(secret, StringComparison.OrdinalIgnoreCase)));

    private static bool LooksLikeToken(string text)
    {
        if (text.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var length = 0;
        bool hasLetter = false, hasDigit = false;
        foreach (var c in text)
        {
            length = char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '_' or '-' ? length + 1 : 0;
            hasLetter = length > 0 && (hasLetter || char.IsAsciiLetter(c));
            hasDigit = length > 0 && (hasDigit || char.IsAsciiDigit(c));
            if (length >= TokenLength && hasLetter && hasDigit)
            {
                return true;
            }
        }

        return false;
    }

    private static bool Same(string one, string other) => one.Equals(other, StringComparison.OrdinalIgnoreCase);
}
