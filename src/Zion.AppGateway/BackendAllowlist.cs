using System.Net;
using System.Net.Sockets;
using Network = System.Net.IPNetwork;

namespace Zion.AppGateway;

/// <summary>
/// Where the gateway may send proxied requests, from Gateway:AllowedBackends (host names, "*.domain",
/// IP addresses or CIDR ranges). With entries, only those are allowed in every environment; without,
/// public names and addresses are allowed, and private/local ones only in Development and Test.
/// Link-local and cloud metadata addresses are refused unless that exact IP is listed.
/// The resolved address is checked again when connecting, because a public name can point inside.
/// </summary>
public sealed class BackendAllowlist
{
    // Link-local and cloud metadata addresses.
    private static readonly Network[] NeverNetworks =
        Array.ConvertAll(["169.254.0.0/16", "fe80::/10"], Network.Parse);

    private static readonly IPAddress[] NeverAddresses =
        Array.ConvertAll(["168.63.129.16", "100.100.100.200", "fd00:ec2::254"], IPAddress.Parse);

    // Private, local and reserved networks.
    private static readonly Network[] InternalNetworks = Array.ConvertAll(
        [
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "172.16.0.0/12", "192.0.0.0/24",
            "192.168.0.0/16", "198.18.0.0/15", "224.0.0.0/4", "240.0.0.0/4", "::/128", "::1/128",
            "fc00::/7", "fec0::/10", "ff00::/8", "2001::/32", "2002::/16", "64:ff9b:1::/48",
        ],
        Network.Parse);

    private static readonly string[] InternalNameSuffixes = ["localhost", "local", "internal", "home.arpa"];

    private bool HasEntries => Hosts.Count + Wildcards.Count + Addresses.Count + Networks.Count > 0;
    private bool AllowInternal { get; init; }
    private IReadOnlyList<string> Hosts { get; init; } = [];
    private IReadOnlyList<string> Wildcards { get; init; } = [];
    private IReadOnlyList<IPAddress> Addresses { get; init; } = [];
    private IReadOnlyList<Network> Networks { get; init; } = [];

    public static BackendAllowlist From(IConfiguration configuration, IHostEnvironment environment)
    {
        var section = configuration.GetSection("Gateway:AllowedBackends");
        if (!string.IsNullOrWhiteSpace(section.Value))
        {
            throw new InvalidOperationException(
                "Gateway:AllowedBackends must be a list. As an environment variable, name it Gateway__AllowedBackends__0.");
        }

        var entries = (section.Get<string[]>() ?? []).Select(e => e?.Trim() ?? "").Where(e => e.Length > 0).ToArray();
        List<string> hosts = [], wildcards = [];
        List<IPAddress> addresses = [];
        List<Network> networks = [];

        foreach (var entry in entries)
        {
            if (entry.Contains("://", StringComparison.Ordinal))
            {
                throw InvalidEntry(entry);
            }

            if (entry.Contains('/'))
            {
                networks.Add(Network.TryParse(entry, out var network) ? network : throw InvalidEntry(entry));
            }
            else if (IPAddress.TryParse(entry, out var address))
            {
                addresses.Add(Unwrap(address));
            }
            else if (entry.StartsWith("*.", StringComparison.Ordinal))
            {
                wildcards.Add(TryNormalizeHost(entry[2..], out var suffix) ? suffix : throw InvalidEntry(entry));
            }
            else
            {
                hosts.Add(TryNormalizeHost(entry, out var host) ? host : throw InvalidEntry(entry));
            }
        }

        return new BackendAllowlist
        {
            AllowInternal = environment.IsDevelopment() || environment.IsEnvironment("Test"),
            Hosts = hosts,
            Wildcards = wildcards,
            Addresses = addresses,
            Networks = networks,
        };
    }

    public string? Problem(Uri address)
    {
        var host = NormalizeHost(address.IdnHost);
        return IPAddress.TryParse(host, out var ip) ? CheckIp(ip, host) : CheckName(host);
    }

    public IPAddress[] AllowedAddresses(string host, IPAddress[] resolved)
    {
        var name = NormalizeHost(host);
        if (resolved.Length == 0)
        {
            throw new HttpRequestException($"'{name}' has no address.");
        }

        if (IPAddress.TryParse(name, out var literal))
        {
            return OrThrow(CheckIp(literal, name), [.. resolved]);
        }

        var allowedInternal = IsNameListed(name) || AllowInternal;
        var allowed = resolved.Where(address => MayUse(address, allowedInternal)).ToArray();
        var problem = CheckName(name) ?? (allowed.Length == 0
            ? RefusedProblem(name, resolved.First(address => !MayUse(address, allowedInternal)))
            : null);
        return OrThrow(problem, allowed);
    }

    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancel)
    {
        var endpoint = context.DnsEndPoint;
        var host = NormalizeHost(endpoint.Host);
        var resolved = IPAddress.TryParse(host, out var literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(host, cancel);

        var addresses = AllowedAddresses(host, resolved);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, cancel);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return new NetworkStream(socket, ownsSocket: true);
    }

    private string? CheckIp(IPAddress address, string host)
    {
        var value = Unwrap(address);
        if (IsRefusedMetadata(value))
        {
            return MetadataRefusal($"{value} is", "which can hand out the gateway's own credentials.");
        }

        return Check(host, IsListed(value), IsInternal(value));
    }

    private string? CheckName(string host) => Check(host, IsNameListed(host), IsInternalName(host));

    private string? Check(string host, bool listed, bool isInternal)
    {
        if (HasEntries)
        {
            return listed ? null : $"'{host}' is not in Gateway:AllowedBackends.";
        }

        return isInternal && !AllowInternal ? PrivateRefusal($"'{host}' is", host) : null;
    }

    private static string MetadataRefusal(string lead, string tail) =>
        $"{lead} a link-local or cloud metadata address, {tail}";

    private static string PrivateRefusal(string lead, string name) =>
        $"{lead} a private or local address. If that is right, add '{name}' to Gateway:AllowedBackends.";

    private bool MayUse(IPAddress address, bool allowedInternal)
    {
        var value = Unwrap(address);
        return !IsRefusedMetadata(value) && (allowedInternal || !IsInternal(value));
    }

    private bool IsRefusedMetadata(IPAddress value) => IsNever(value) && !IsListedExactly(value);

    private string RefusedProblem(string name, IPAddress address)
    {
        var value = Unwrap(address);
        return IsRefusedMetadata(value)
            ? MetadataRefusal($"'{name}' points to {value},", "which is not allowed.")
            : PrivateRefusal($"'{name}' points to {value},", name);
    }

    private static IPAddress[] OrThrow(string? problem, IPAddress[] addresses) =>
        problem is null ? addresses : throw new HttpRequestException(problem);

    private bool IsListed(IPAddress address) =>
        Addresses.Any(entry => entry.Equals(address)) || Networks.Any(network => network.Contains(address));

    private bool IsListedExactly(IPAddress address) => Addresses.Any(entry => entry.Equals(address));

    private bool IsNameListed(string host) =>
        Hosts.Contains(host)
        || Wildcards.Any(suffix => host.Length > suffix.Length + 1 && host.EndsWith("." + suffix, StringComparison.Ordinal));

    private static bool IsNever(IPAddress address) =>
        NeverNetworks.Any(network => network.Contains(address)) || NeverAddresses.Any(entry => entry.Equals(address));

    private static bool IsInternal(IPAddress address) =>
        InternalNetworks.Any(network => network.Contains(address));

    private static bool IsInternalName(string host) =>
        !host.Contains('.')
        || InternalNameSuffixes.Any(suffix =>
            host.Equals(suffix, StringComparison.Ordinal) || host.EndsWith("." + suffix, StringComparison.Ordinal));

    private static IPAddress Unwrap(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();

        // 64:ff9b::/96 embeds an IPv4 address in the last four bytes.
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b && IsZero(bytes, 4, 8))
        {
            return new IPAddress(bytes.AsSpan(12, 4));
        }

        // ::a.b.c.d, except :: and ::1, is IPv4-compatible.
        return IsZero(bytes, 0, 12) && !IsZero(bytes, 12, 4) && !(IsZero(bytes, 12, 3) && bytes[15] == 1)
            ? new IPAddress(bytes.AsSpan(12, 4))
            : address;
    }

    private static bool IsZero(byte[] bytes, int start, int count) =>
        bytes.AsSpan(start, count).IndexOfAnyExcept((byte)0) < 0;

    internal static string NormalizeHost(string host)
    {
        if (host.Length > 1 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        host = host.TrimEnd('.');
        return IPAddress.TryParse(host, out _) || !TryUriHost(host, out var normalized)
            ? host.ToLowerInvariant()
            : normalized;
    }

    internal static bool TryNormalizeHost(string name, out string normalized)
    {
        normalized = "";
        var trimmed = name.EndsWith('.') ? name[..^1] : name;
        if (name.Length == 0
            || name.Any(c => char.IsWhiteSpace(c)
                || c is '*' or '/' or '\\' or ':' or '@' or '?' or '#' or '[' or ']' or '%')
            || trimmed.Length == 0 || trimmed.StartsWith('.') || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return TryUriHost(trimmed, out normalized);
    }

    private static bool TryUriHost(string host, out string normalized)
    {
        normalized = Uri.TryCreate($"http://{host}/", UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.IdnHost.TrimEnd('.').ToLowerInvariant()
            : "";
        return normalized.Length > 0;
    }

    private static InvalidOperationException InvalidEntry(string entry) =>
        new($"Gateway:AllowedBackends entry '{entry}' is not a host name, '*.domain', IP address or CIDR range. Leave out https://, ports and paths.");
}
