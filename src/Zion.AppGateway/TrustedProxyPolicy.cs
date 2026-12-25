using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Network = System.Net.IPNetwork;

namespace Zion.AppGateway;

/// <summary>
/// Who may tell the gateway the client's IP (X-Forwarded-For) and scheme (X-Forwarded-Proto).
/// Set Gateway:TrustedProxies to a list of IPs or CIDRs, or "*" to trust any sender.
/// When the setting is empty, the gateway trusts any sender only where that is safe:
/// on Azure App Service (whose front end adds the real client IP) and in Development/Test.
/// Anywhere else the forwarded headers are ignored, so a client cannot fake its IP.
/// On App Service a list names the proxies in front of its front end, such as Cloudflare.
/// </summary>
public sealed class TrustedProxyPolicy
{
    public bool Enabled { get; private init; }
    public bool TrustAny { get; private init; }
    public bool OnAppService { get; private init; }
    public IReadOnlyList<IPAddress> Proxies { get; private init; } = [];
    public IReadOnlyList<Network> Networks { get; private init; } = [];

    public static TrustedProxyPolicy From(IConfiguration configuration, IHostEnvironment environment)
    {
        var entries = (configuration.GetSection("Gateway:TrustedProxies").Get<string[]>() ?? [])
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e.Trim())
            .ToArray();
        var onAppService = !string.IsNullOrEmpty(configuration["WEBSITE_HOSTNAME"])
            || !string.IsNullOrEmpty(configuration["WEBSITE_INSTANCE_ID"]);

        if (entries.Length > 0)
        {
            if (entries.Contains("*"))
            {
                return new() { Enabled = true, TrustAny = true };
            }

            var proxies = new List<IPAddress>();
            var networks = new List<Network>();
            foreach (var entry in entries)
            {
                if (IPAddress.TryParse(entry, out var address))
                {
                    proxies.Add(address);
                }
                else if (Network.TryParse(entry, out var network))
                {
                    networks.Add(network);
                }
                else
                {
                    throw new InvalidOperationException(
                        $"Gateway:TrustedProxies entry '{entry}' is not an IP address or CIDR range.");
                }
            }

            return new() { Enabled = true, OnAppService = onAppService, Proxies = proxies, Networks = networks };
        }

        return onAppService || environment.IsDevelopment() || environment.IsEnvironment("Test")
            ? new() { Enabled = true, TrustAny = true }
            : new() { Enabled = false };
    }

    /// <summary>Adds the steps that read the headers. Each one goes back along the way of the request.</summary>
    public void UseIn(IApplicationBuilder app)
    {
        if (!Enabled)
        {
            return;
        }

        if (TrustAny || OnAppService)
        {
            // One proxy only: what it adds is the last address in the header, and a client can fake the ones before.
            app.UseForwardedHeaders(Options(limit: 1));
        }

        if (!TrustAny)
        {
            // Stops at the first sender that is not on the list, so no limit is needed.
            var options = Options(limit: null);
            foreach (var proxy in Proxies)
            {
                options.KnownProxies.Add(proxy);
            }

            foreach (var network in Networks)
            {
                options.KnownIPNetworks.Add(network);
            }

            app.UseForwardedHeaders(options);
        }
    }

    private static ForwardedHeadersOptions Options(int? limit)
    {
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = limit,
        };
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        return options;
    }
}
