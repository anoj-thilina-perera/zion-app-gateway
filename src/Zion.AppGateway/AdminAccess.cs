using System.Net;
using System.Text.RegularExpressions;

namespace Zion.AppGateway;

/// <summary>
/// Who may see the admin page. It is off until Gateway:AdminKeys has the hash of a key. Only in
/// Development it works without one. The browser sends the key in a header of its own and never in a
/// cookie: in path mode the apps behind the gateway share its address, so they could use a cookie.
/// </summary>
public sealed class AdminAccess
{
    public const string KeysSetting = "Gateway:AdminKeys";
    public const string HostSetting = "Gateway:AdminHost";
    public const string KeyHeader = "X-Admin-Key";

    private static readonly Regex Hash = new(@"^[0-9A-Fa-f]{64}\z");

    private readonly HashSet<string> _hashes;
    private readonly bool _isDevelopment;

    private AdminAccess(HashSet<string> hashes, bool isDevelopment, string? host)
    {
        _hashes = hashes;
        _isDevelopment = isDevelopment;
        Host = host;
    }

    public bool IsOn => _isDevelopment || _hashes.Count > 0;

    /// <summary>The only host name that has the admin page, or null when every host name has it.</summary>
    public string? Host { get; }

    /// <exception cref="InvalidOperationException">A key isn't written as a hash.</exception>
    public static AdminAccess From(IConfiguration configuration, IHostEnvironment environment)
    {
        var keys = configuration.GetSection(KeysSetting);
        if (!string.IsNullOrEmpty(keys.Value))
        {
            throw new InvalidOperationException($"{KeysSetting} must be a list. As an app setting, name the first one {KeysSetting.Replace(":", "__")}__0.");
        }

        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys.GetChildren())
        {
            // The value isn't in the message, because it may be the key itself.
            hashes.Add(key.Value is { } value && Hash.IsMatch(value)
                ? value
                : throw new InvalidOperationException($"{KeysSetting}:{key.Key} is not a hash. Add the hash that 'new-key' prints, never the key itself."));
        }

        var host = configuration[HostSetting]?.Trim() is { Length: > 0 } setting ? setting : null;
        if (host is not null && Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw new InvalidOperationException($"{HostSetting} is '{host}'. Use only the host name, without https://, a port or a path.");
        }

        return new AdminAccess(hashes, environment.IsDevelopment(), host);
    }

    public bool IsAdminHost(HttpContext context) =>
        Host is not null && string.Equals(context.Request.Host.Host, Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>Why this request may not see the gateway's data, or null when it may.</summary>
    public (int Status, string Error)? Refusal(HttpContext context)
    {
        if (!IsOn)
        {
            return (StatusCodes.Status404NotFound, $"The admin page is off. To turn it on, add the hash of an admin key to {KeysSetting}.");
        }

        if (Host is not null && !IsAdminHost(context))
        {
            return (StatusCodes.Status404NotFound, "The admin page isn't on this host name.");
        }

        if (_hashes.Count == 0)
        {
            return null;
        }

        if (!context.Request.IsHttps && !_isDevelopment && !IsLocal(context.Connection.RemoteIpAddress))
        {
            return (StatusCodes.Status403Forbidden, "The admin page needs https. If you already use it, add the proxy in front of the gateway to Gateway:TrustedProxies.");
        }

        var key = context.Request.Headers[KeyHeader].ToString();
        return key.Length == 0 ? (StatusCodes.Status401Unauthorized, "Enter the admin key.")
            : _hashes.Contains(ApiKey.Hash(key)) ? null
            : (StatusCodes.Status401Unauthorized, "This key isn't valid.");
    }

    private static bool IsLocal(IPAddress? address) => address is not null && IPAddress.IsLoopback(address);
}
