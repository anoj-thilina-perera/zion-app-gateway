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
    /// <param name="basis">With it, nothing is changed when somebody else published in the meantime.</param>
    public PublishResult Publish(IReadOnlyDictionary<string, byte[]> files, string? note, Basis? basis = null) =>
        Switch(basis, () => Problems(files), () => routes.Store.Add(files, string.IsNullOrWhiteSpace(note) ? null : note.Trim().ReplaceLineEndings(" ")));

    /// <summary>Goes back to an older version, or forward again.</summary>
    /// <exception cref="DirectoryNotFoundException">The version doesn't exist.</exception>
    public PublishResult Use(string version, Basis? basis = null) =>
        Switch(basis, () => ProblemsWhenUsed(routes.Store.Read(version)), () => version);

    private PublishResult Switch(Basis? basis, Func<IReadOnlyList<string>> check, Func<string> store)
    {
        lock (_gate)
        {
            if (basis is not null && routes.Store.Current() is var current && current != basis.Version)
            {
                return new PublishResult(current, [], IsOutdated: true);
            }

            var problems = check();
            if (problems.Count > 0)
            {
                return new PublishResult(null, problems);
            }

            var version = store();
            routes.Store.Use(version);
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
