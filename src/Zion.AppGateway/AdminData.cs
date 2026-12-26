using System.Text;
using Yarp.ReverseProxy;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>What the admin page shows, as objects for JSON. Everything is what the gateway uses now.</summary>
public sealed class AdminData(
    IProxyStateLookup lookup,
    IConfiguration configuration,
    IHostEnvironment environment,
    TokenAuth tokenAuth,
    AdminAccess access,
    CheckedConfigProvider provider,
    RedirectEndpoints redirects,
    ApiClients clients,
    Traffic traffic,
    RecentRequests recent,
    TimeProvider time,
    StoredRoutes? stored = null)
{
    public object Overview()
    {
        var state = provider.State;
        var editingOff = access.EditingIsOff(stored is not null);
        var routes = lookup.GetRoutes().Select(route => route.Config)
            .OrderBy(route => route.RouteId, StringComparer.OrdinalIgnoreCase).ToList();
        return new
        {
            Now = time.GetUtcNow(),
            // Counts and health are those of one instance, so with several the numbers change between reloads.
            Instance = Environment.MachineName,
            Environment = environment.EnvironmentName,
            Hosts = new { Dev = HostOf("dev"), Qa = HostOf("qa") },
            TokenChecks = tokenAuth.IsEnabled,
            Editing = new { IsOn = editingOff is null, Reason = editingOff, Warning = access.EditingWarning(stored is not null) },
            Config = new
            {
                state.InUseSince,
                Refused = state.Refused is { } refused ? new { refused.At, refused.Problems } : null,
                From = (state.Routes?.From ?? RoutesFrom.Deployment).ToString().ToLowerInvariant(),
                state.Routes?.Version,
            },
            Services = routes.Where(route => ServiceOf(route) is not null)
                .GroupBy(route => ServiceOf(route)!, StringComparer.OrdinalIgnoreCase)
                .Select(service => new
                {
                    Name = service.Key,
                    Path = ProductionPrefixOf(service.First()),
                    Routes = service.ToDictionary(route => EnvironmentOf(route)!, route => route.RouteId),
                }),
            Routes = routes.Select(RouteOf),
            Clusters = lookup.GetClusters().OrderBy(cluster => cluster.ClusterId, StringComparer.OrdinalIgnoreCase).Select(ClusterOf),
            Redirects = redirects.Rules.OrderBy(rule => rule.Id, StringComparer.OrdinalIgnoreCase),
            Clients = clients.All.OrderBy(client => client.Name, StringComparer.OrdinalIgnoreCase).Select(client => new
            {
                client.Name,
                client.Environment,
                client.Routes,
                client.RequestsPerMinute,
                client.RequestsPerDay,
                Usage = clients.UsageOf(client),
            }),
            Traffic = traffic.Rows().Select(row => new
            {
                row.Route,
                row.AnsweredBy,
                row.Requests,
                row.Denied,
                row.Limited,
                row.Failed,
                P50 = Milliseconds(row.P50),
                P95 = Milliseconds(row.P95),
                P99 = Milliseconds(row.P99),
            }),
        };
    }

    /// <summary>The most recent requests of this instance, the newest first.</summary>
    public object Requests()
    {
        if (!recent.IsOn)
        {
            return new { IsOn = false };
        }

        var list = recent.Read();
        return new { IsOn = true, Instance = Environment.MachineName, recent.Keeps, list.Since, list.Requests };
    }

    public void ClearRequests() => recent.Clear();

    /// <summary>All published versions, or none when the routes come with the deployment.</summary>
    /// <exception cref="IOException">The storage can't be read.</exception>
    public object Versions() => stored is null
        ? new { IsOn = false }
        : new { IsOn = true, Current = stored.Store.Current(), Versions = stored.Store.Versions() };

    /// <summary>The files of a version as they were published, or null when it doesn't exist.</summary>
    /// <exception cref="IOException">The storage can't be read.</exception>
    public object? Version(string name) =>
        FilesOf(name) is { } files
            ? new { Name = name, Files = files.ToDictionary(file => file.Key, file => Encoding.UTF8.GetString(file.Value)) }
            : null;

    /// <summary>A version as a file to keep somewhere else, or null when it doesn't exist.</summary>
    /// <exception cref="IOException">The storage can't be read.</exception>
    /// <exception cref="FormatException">A file of the version isn't valid JSON.</exception>
    public Backup? BackupOf(string name) => FilesOf(name) is { } files ? Backup.Of(name, files, time.GetUtcNow()) : null;

    private IReadOnlyDictionary<string, byte[]>? FilesOf(string name)
    {
        // The name becomes part of a path, so nothing else may be in it.
        if (stored is null || RouteStore.ParseName(name) != name)
        {
            return null;
        }

        stored.Store.ThrowWhenGone();
        try
        {
            return stored.Store.Read(name);
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Who published or chose a version, the newest first.</summary>
    /// <param name="olderThan">The last record the page has, to get the ones after it.</param>
    /// <exception cref="IOException">The storage can't be read.</exception>
    public object Audit(string? olderThan)
    {
        if (stored is null)
        {
            return new { IsOn = false };
        }

        stored.Store.ThrowWhenGone();
        var page = stored.Store.Audit.Read(olderThan, count: 50);
        return new { IsOn = true, page.Entries, page.HasMore };
    }

    private object RouteOf(RouteConfig route) => new
    {
        Id = route.RouteId,
        Environment = EnvironmentOf(route),
        Service = ServiceOf(route),
        route.Match.Path,
        Hosts = route.Match.Hosts ?? [],
        Methods = route.Match.Methods ?? [],
        Url = UrlOf(route),
        Cluster = route.ClusterId,
        Split = SplitMiddleware.SplitOf(route) is { } split ? new { split.Cluster, split.Percent } : null,
        Token = route.AuthorizationPolicy != TokenAuth.PolicyName ? "no" : tokenAuth.IsSetUpFor(route) ? "yes" : "notSetUp",
        ApiKey = !RouteConventions.IsSet(route, GatewayConfigFilter.RequireApiKey) ? "no"
            : clients.All.Any(client => client.MayUse(route)) ? "yes" : "noClient",
        Cors = route.Metadata?.GetValueOrDefault(GatewayConfigFilter.CorsKey),
        Mock = route.Metadata?.GetValueOrDefault(GatewayConfigFilter.MockKey),
        CacheSeconds = CachePolicy.SecondsOf(route),
        KeepPrefix = RouteConventions.IsSet(route, RouteConventions.KeepPrefix),
        Disabled = RouteConventions.IsDisabled(route),
    };

    private static object ClusterOf(ClusterState cluster)
    {
        var config = cluster.Model.Config;
        return new
        {
            Id = cluster.ClusterId,
            Backends = cluster.DestinationsState.AllDestinations
                .OrderBy(backend => backend.DestinationId, StringComparer.OrdinalIgnoreCase)
                .Select(backend => new
                {
                    Name = backend.DestinationId,
                    backend.Model.Config.Address,
                    Health = StatusPage.Health(backend.Health).ToString().ToLowerInvariant(),
                }),
            Sticky = config.SessionAffinity?.Enabled == true,
            HealthChecks = config.HealthCheck?.Active?.Enabled == true,
            Timeout = config.HttpRequest?.ActivityTimeout,
        };
    }

    private string? HostOf(string name) =>
        configuration[$"Gateway:Hosts:{name}"] is { } host && !string.IsNullOrWhiteSpace(host) ? host : null;

    /// <summary>The name is checked too, because somebody may have written "Service" by hand on another route.</summary>
    private static string? ServiceOf(RouteConfig route) =>
        route.Metadata?.GetValueOrDefault(GatewayConfigFilter.ServiceKey) is { } service
        && route.RouteId.Equals($"{EnvironmentOf(route)}-{service}", StringComparison.OrdinalIgnoreCase)
            ? service
            : null;

    private static string? EnvironmentOf(RouteConfig route) => route.Metadata?.GetValueOrDefault(GatewayConfigFilter.EnvironmentKey);

    private string? ProductionPrefixOf(RouteConfig route)
    {
        var prefix = RouteConventions.GetPrefix(route);
        return EnvironmentOf(route) is { } name && HostOf(name) is null ? prefix?[$"/{name}".Length..] : prefix;
    }

    /// <summary>An address to open in a browser, or null when the route has none, such as one for POST only.</summary>
    private string? UrlOf(RouteConfig route)
    {
        var path = RouteConventions.GetPrefix(route) is { } prefix ? prefix + "/" : route.Match.Path;
        var host = route.Match.Hosts?.FirstOrDefault();
        var opensInBrowser = path is not null && !path.Contains('{') && host?.Contains('*') != true
            && (route.Match.Methods is not { Count: > 0 } methods || methods.Contains("GET", StringComparer.OrdinalIgnoreCase));
        // The page's own host name has no routes, and nothing says which other host names the gateway has.
        return !opensInBrowser ? null
            : host is not null ? $"//{host}{path}"
            : access.Host is null ? path
            : null;
    }

    private static double? Milliseconds(TimeSpan? duration) => duration is { } value ? Math.Round(value.TotalMilliseconds, 1) : null;
}
