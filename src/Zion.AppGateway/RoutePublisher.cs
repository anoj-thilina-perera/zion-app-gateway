using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.Primitives;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>The version that somebody looked at before changing something. Null when nothing was published then.</summary>
public sealed record Basis(string? Version);

/// <summary>The version that is published now, or why nothing was changed.</summary>
public sealed record PublishResult(string? Version, IReadOnlyList<string> Problems, bool IsOutdated = false);

/// <summary>
/// Checks route files and publishes them, for the commands and for the admin page. The checks and settings
/// are the same as in the running gateway, and the routes in use don't change until a version is published.
/// Every change gets a record in the audit log.
/// </summary>
/// <param name="inUse">The routes in use now, to notice an environment that got lost.</param>
public sealed class RoutePublisher(
    StoredRoutes routes, IConfiguration configuration, ConfigChecks checks, Func<IReadOnlyList<RouteConfig>> inUse)
{
    private readonly object _gate = new();

    public bool HasStorage => Directory.Exists(routes.Store.Folder);

    /// <summary>The files to change: the published ones, or those the gateway uses when nothing is published.</summary>
    public (string? Version, IReadOnlyDictionary<string, byte[]> Files) Start() =>
        routes.Store.Current() is { } version ? (version, routes.Store.Read(version)) : (null, routes.Loaded.Files);

    /// <summary>Why these files can't be published, or nothing when they can.</summary>
    public IReadOnlyList<string> Problems(IReadOnlyDictionary<string, byte[]> files) =>
        routes.Loaded.Files.ContainsKey(ServiceList.FileName) && !files.ContainsKey(ServiceList.FileName)
            ? [$"The new version has no {ServiceList.FileName}, so the routes of all services would be gone. If that is right, add one with \"Services\": {{}}."]
            : ProblemsWhenUsed(files);

    private IReadOnlyList<string> ProblemsWhenUsed(IReadOnlyDictionary<string, byte[]> files)
    {
        var candidate = LoadedRoutes.Read(RoutesFrom.Storage, null, files);
        if (candidate.Problems.Count > 0)
        {
            return candidate.Problems;
        }

        using var withCandidate = ConfigurationWith(candidate.Values);
        return checks.Read(withCandidate, inUse()).Problems;
    }

    /// <summary>Publishes the files as a new version, unless they have a problem.</summary>
    /// <param name="who">For the audit log.</param>
    /// <param name="basis">With it, nothing is changed when somebody else published in the meantime.</param>
    public PublishResult Publish(IReadOnlyDictionary<string, byte[]> files, string? note, string who, Basis? basis = null)
    {
        lock (_gate)
        {
            var before = Before(basis);
            if (IsOutdated(basis, before) is { } outdated)
            {
                return outdated;
            }

            var problems = Problems(files);
            if (problems.Count > 0)
            {
                return new PublishResult(null, problems);
            }

            var line = string.IsNullOrWhiteSpace(note) ? null : note.Trim().ReplaceLineEndings(" ");
            return Switch(AuditLog.Published, before, routes.Store.Add(files, line), files, line, who);
        }
    }

    /// <summary>Goes back to an older version, or forward again.</summary>
    /// <exception cref="DirectoryNotFoundException">The version doesn't exist.</exception>
    public PublishResult Use(string version, string who, Basis? basis = null)
    {
        lock (_gate)
        {
            var before = Before(basis);
            if (IsOutdated(basis, before) is { } outdated)
            {
                return outdated;
            }

            var files = routes.Store.Read(version);
            var problems = ProblemsWhenUsed(files);
            return problems.Count > 0 ? new PublishResult(null, problems) : Switch(AuditLog.Used, before, version, files, null, who);
        }
    }

    /// <summary>
    /// The version in use until now. The commands don't care which one it is, so they also work when the
    /// folder doesn't exist yet or its file "current" is broken.
    /// </summary>
    private string? Before(Basis? basis)
    {
        try
        {
            return routes.Store.Current();
        }
        catch (Exception ex) when (basis is null && ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static PublishResult? IsOutdated(Basis? basis, string? current) =>
        basis is null || basis.Version == current ? null : new PublishResult(current, [], IsOutdated: true);

    private PublishResult Switch(
        string action, string? before, string version, IReadOnlyDictionary<string, byte[]> files, string? note, string who)
    {
        // The record comes first, so no change is without one. When the change then fails, it's taken back.
        var record = before == version ? null
            : routes.Store.Audit.Add(action, version, before, who, note, ChangesSince(before, files));
        try
        {
            routes.Store.Use(version);
        }
        catch when (record is not null)
        {
            routes.Store.Audit.Remove(record);
            throw;
        }

        try
        {
            routes.Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is published. The gateway looks again in a few seconds, like all others.
        }

        return new PublishResult(version, []);
    }

    /// <summary>Null when the version before can't be read, which must not stop anybody from replacing it.</summary>
    private IReadOnlyList<RouteChange>? ChangesSince(string? before, IReadOnlyDictionary<string, byte[]> files)
    {
        if (before is null)
        {
            return routes.Loaded.Problems.Count == 0 ? RouteChanges.Between(routes.Loaded.Files, files) : null;
        }

        try
        {
            return RouteChanges.Between(routes.Store.Read(before), files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>All settings as they are, but with these routes instead of the ones in use.</summary>
    private ConfigurationRoot ConfigurationWith(IDictionary<string, string?> values) =>
        new([.. ((IConfigurationRoot)configuration).Providers.Select(provider => provider == routes
            ? new MemoryConfigurationProvider(new MemoryConfigurationSource { InitialData = values })
            : (IConfigurationProvider)new Unchanged(provider))]);

    /// <summary>
    /// A provider as it is now. A new configuration loads its providers again, and the running gateway
    /// would take that for a change.
    /// </summary>
    private sealed class Unchanged(IConfigurationProvider provider) : IConfigurationProvider
    {
        private static readonly IChangeToken Never = new CancellationChangeToken(CancellationToken.None);

        public void Load()
        {
        }

        public bool TryGet(string key, out string? value) => provider.TryGet(key, out value);

        public IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath) => provider.GetChildKeys(earlierKeys, parentPath);

        public IChangeToken GetReloadToken() => Never;

        public void Set(string key, string? value) => throw new NotSupportedException();
    }
}
