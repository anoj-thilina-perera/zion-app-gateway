namespace Zion.AppGateway;

/// <summary>
/// Makes a backend's own links and cookies work behind a gateway prefix.
/// <list type="bullet">
/// <item>Location: "/login" becomes "/dev/shop/api/login". A redirect to a backend's own host
/// becomes a relative path, so the client stays on the gateway.</item>
/// <item>Set-Cookie Path: "/" becomes the app path, so the app's UI and API share the cookie
/// and dev and QA no longer overwrite each other on the shared origin.</item>
/// </list>
/// Applied to every route that has a stripped prefix; KeepPrefix routes (for example a sign-in server)
/// already own their path and are left alone.
/// </summary>
public sealed class ResponseRewriter
{
    private readonly string _prefix;
    private readonly string _appPath;
    private readonly HashSet<string> _backendAuthorities;

    public ResponseRewriter(string prefix, string appPath, IEnumerable<string> backendAddresses)
    {
        _prefix = prefix.TrimEnd('/');
        _appPath = appPath.Length > 1 ? appPath.TrimEnd('/') : appPath;
        _backendAuthorities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var address in backendAddresses)
        {
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri)
                && !string.IsNullOrEmpty(uri.Authority))
            {
                _backendAuthorities.Add(uri.Authority);
            }
        }
    }

    /// <summary>Null means "leave the header as it is".</summary>
    public string? RewriteLocation(string? value, HostString gatewayHost, Func<string, bool> isGatewayRoute)
    {
        if (string.IsNullOrEmpty(value) || value.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        // A path may contain "://" in its query; only a real absolute http(s) URL is parsed as one.
        if (value.StartsWith('/'))
        {
            return IsUnder(value, _appPath) ? null : _prefix + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var path = uri.PathAndQuery + uri.Fragment;
        if (_backendAuthorities.Contains(uri.Authority))
        {
            // The backend host must never reach the browser.
            return IsUnder(path, _appPath) ? path : _prefix + path;
        }

        if (IsGatewayHost(uri, gatewayHost))
        {
            return IsUnder(path, _appPath) || isGatewayRoute(uri.AbsolutePath) ? null : _prefix + path;
        }

        return null;
    }

    /// <summary>Moves the cookie path under the gateway prefix, keeping every other attribute.</summary>
    public string RewriteCookie(string cookie)
    {
        var parts = cookie.Split(';');
        var nameValue = parts[0];
        if (nameValue.TrimStart().StartsWith("__Host-", StringComparison.OrdinalIgnoreCase))
        {
            return cookie;
        }

        var lastPathIndex = -1;
        string? path = null;
        for (var i = 1; i < parts.Length; i++)
        {
            if (TryGetPath(parts[i], out var value))
            {
                lastPathIndex = i;
                path = value;
            }
        }

        if (lastPathIndex < 0 || string.IsNullOrEmpty(path) || !path.StartsWith('/'))
        {
            return cookie;
        }

        string newPath;
        if (path == "/")
        {
            newPath = _appPath;
        }
        else if (IsUnder(path, _appPath))
        {
            return cookie;
        }
        else
        {
            newPath = _prefix + path;
        }

        var rebuilt = new List<string> { nameValue };
        for (var i = 1; i < parts.Length; i++)
        {
            if (i == lastPathIndex)
            {
                rebuilt.Add("Path=" + newPath);
            }
            else if (!TryGetPath(parts[i], out _))
            {
                var part = parts[i].Trim();
                if (part.Length > 0)
                {
                    rebuilt.Add(part);
                }
            }
        }

        return string.Join("; ", rebuilt);
    }

    private static bool TryGetPath(string part, out string value)
    {
        var trimmed = part.Trim();
        var equals = trimmed.IndexOf('=');
        var name = equals < 0 ? trimmed : trimmed[..equals].Trim();
        if (!name.Equals("Path", StringComparison.OrdinalIgnoreCase))
        {
            value = "";
            return false;
        }

        value = equals < 0 ? "" : trimmed[(equals + 1)..].Trim();
        return true;
    }

    private static bool IsGatewayHost(Uri uri, HostString gatewayHost)
    {
        if (!string.Equals(uri.Host, gatewayHost.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return NormalizePort(uri.Port) == NormalizePort(gatewayHost.Port);
    }

    private static int NormalizePort(int? port) =>
        port is null or 80 or 443 ? 0 : port.Value;

    internal static bool IsUnder(string value, string basePath)
    {
        if (value.Equals(basePath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (value.Length <= basePath.Length
            || !value.StartsWith(basePath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return value[basePath.Length] is '/' or '?' or '#';
    }
}
