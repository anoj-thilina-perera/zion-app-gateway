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
    public const string SharedHostSetting = "Gateway:EditOnSharedHost";
    public const string KeyHeader = "X-Admin-Key";

    private static readonly Regex Hash = new(@"^[0-9A-Fa-f]{64}\z");

    /// <summary>The hash of every key, and its place in the settings.</summary>
    private readonly Dictionary<string, string> _places;
    private readonly bool _isDevelopment;
    private readonly bool _editsOnSharedHost;

    private AdminAccess(Dictionary<string, string> places, bool isDevelopment, string? host, bool editsOnSharedHost)
    {
        _places = places;
        _isDevelopment = isDevelopment;
        Host = host;
        _editsOnSharedHost = editsOnSharedHost;
    }

    public bool IsOn => _isDevelopment || _places.Count > 0;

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

        var places = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys.GetChildren())
        {
            // The value isn't in the message, because it may be the key itself.
            places.TryAdd(key.Value is { } value && Hash.IsMatch(value)
                ? value
                : throw new InvalidOperationException($"{KeysSetting}:{key.Key} is not a hash. Add the hash that 'new-key' prints, never the key itself."), key.Key);
        }

        var host = configuration[HostSetting]?.Trim() is { Length: > 0 } setting ? setting : null;
        if (host is not null && Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw new InvalidOperationException($"{HostSetting} is '{host}'. Use only the host name, without https://, a port or a path.");
        }

        var editsOnSharedHost = false;
        if (configuration[SharedHostSetting] is { Length: > 0 } shared && !bool.TryParse(shared, out editsOnSharedHost))
        {
            throw new InvalidOperationException($"{SharedHostSetting} is '{shared}'. Use 'true' or 'false'.");
        }

        return new AdminAccess(places, environment.IsDevelopment(), host, editsOnSharedHost);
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

        if (_places.Count == 0)
        {
            return null;
        }

        if (!context.Request.IsHttps && !_isDevelopment && !IsLocal(context.Connection.RemoteIpAddress))
        {
            return (StatusCodes.Status403Forbidden, "The admin page needs https. If you already use it, add the proxy in front of the gateway to Gateway:TrustedProxies.");
        }

        var key = context.Request.Headers[KeyHeader].ToString();
        return key.Length == 0 ? (StatusCodes.Status401Unauthorized, "Enter the admin key.")
            : _places.ContainsKey(ApiKey.Hash(key)) ? null
            : (StatusCodes.Status401Unauthorized, "This key isn't valid.");
    }

    /// <summary>
    /// Why nobody can edit on the page, or null when it's on. In path mode a hijacked app could otherwise
    /// use the key of whoever has the page open, so it needs a host name of its own,
    /// unless Gateway:EditOnSharedHost accepts that risk.
    /// </summary>
    public string? EditingIsOff(bool hasStorage) =>
        Host is null && !_isDevelopment && !_editsOnSharedHost ? $"Editing is off. Set {HostSetting} first, so that the page has a host name that no app shares."
        : !hasStorage ? $"Editing is off. Set {StoredRoutes.FolderSetting} to a folder for the published versions first."
        : null;

    /// <summary>What the page warns about while editing is on, or null.</summary>
    public string? EditingWarning(bool hasStorage) =>
        Host is null && !_isDevelopment && EditingIsOff(hasStorage) is null
            ? $"Editing is on, but this page shares its address with the apps. A hijacked app could use your admin key to change routes. Set {HostSetting} when the gateway has a second host name, and remove {SharedHostSetting}."
            : null;

    /// <summary>
    /// In Development the page works without a key. Then any website that the developer visits could send
    /// a change, so it has to come from the page itself, on this computer.
    /// </summary>
    public (int Status, string Error)? RefusalWithoutKey(HttpContext context)
    {
        if (_places.Count > 0)
        {
            return null;
        }

        var request = context.Request;
        var origin = request.Headers.Origin.ToString();
        var isOwn = origin.Length == 0 || origin.Equals($"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
        return isOwn && IsLocal(request.Host.Host)
            ? null
            : (StatusCodes.Status403Forbidden, "Without an admin key, editing works only on localhost.");
    }

    /// <summary>For the logs: the place of the key in the settings, which may be a name. Never the key.</summary>
    public string Who(HttpContext context) =>
        _places.TryGetValue(ApiKey.Hash(context.Request.Headers[KeyHeader].ToString()), out var place) ? $"admin key {place}" : "somebody without a key";

    private static bool IsLocal(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out var address) && IsLocal(address));

    private static bool IsLocal(IPAddress? address) => address is not null && IPAddress.IsLoopback(address);
}
