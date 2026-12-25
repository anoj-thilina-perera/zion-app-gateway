namespace Zion.AppGateway;

/// <summary>
/// Makes a backend's own links and cookies work behind a gateway prefix.
/// <list type="bullet">
/// <item>Location: "/login" becomes "/dev/shop/app/login". A redirect to the backend's own host
/// becomes a relative path, so the client stays on the gateway.</item>
/// <item>Set-Cookie Path: "/" (or "/app") becomes "/dev/shop/app/", so dev and QA cookies no
/// longer overwrite each other on the shared origin.</item>
/// </list>
/// Applied to every route that has a stripped prefix; KeepPrefix routes (for example Keycloak)
/// already own their path and are left alone.
/// </summary>
public sealed class ResponseRewriter
{
    private readonly string _prefix;
    private readonly string _backendAuthority;

    public ResponseRewriter(string prefix, string? backendAddress)
    {
        _prefix = prefix.TrimEnd('/');
        _backendAuthority = Uri.TryCreate(backendAddress, UriKind.Absolute, out var uri)
            ? uri.Authority
            : "";
    }

    /// <summary>Null means "leave the header as it is".</summary>
    public string? RewriteLocation(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        // Absolute URL: only touch it when it points at this route's own backend.
        // Note Uri.TryCreate treats "/login" as an absolute file URI on Linux, so match the
        // scheme by hand rather than relying on UriKind.Absolute.
        if (value.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || string.IsNullOrEmpty(_backendAuthority)
                || !string.Equals(uri.Authority, _backendAuthority, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            value = uri.PathAndQuery;
        }

        if (!value.StartsWith('/'))
        {
            return null;
        }

        if (string.Equals(value, _prefix, StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(_prefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return _prefix + value;
    }

    /// <summary>Forces the cookie path under the gateway prefix, keeping every other attribute.</summary>
    public string RewriteCookie(string cookie)
    {
        var parts = cookie.Split(';');
        var nameValue = parts[0].Trim();
        string? path = null;
        var rest = new List<string>();

        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i].Trim();
            if (part.Length == 0)
            {
                continue;
            }

            if (part.StartsWith("Path=", StringComparison.OrdinalIgnoreCase))
            {
                path = part[5..].Trim();
                continue;
            }

            rest.Add(part);
        }

        var cookiePath = _prefix + "/";
        if (!string.IsNullOrEmpty(path) && !string.Equals(path, "/", StringComparison.Ordinal))
        {
            // A backend path such as "/app" or "/api" is kept under the prefix.
            cookiePath = _prefix + (path.StartsWith('/') ? path : "/" + path);
        }

        var rebuild = new List<string> { nameValue, $"Path={cookiePath}" };
        rebuild.AddRange(rest);
        return string.Join("; ", rebuild);
    }
}
