using Microsoft.Extensions.Primitives;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>
/// Since when the configuration is in use, and the change that was refused after that, if any.
/// Routes says which version of the route files it is, when they come from the storage.
/// </summary>
public sealed record ConfigState(DateTimeOffset InUseSince, ConfigRefusal? Refused, LoadedRoutes? Routes = null);

public sealed record ConfigRefusal(DateTimeOffset At, IReadOnlyList<string> Problems);

/// <summary>
/// Checks the route files before using them, keeps the last working configuration when a
/// change is bad, and refuses to start when the first configuration is bad.
/// </summary>
public sealed class CheckedConfigProvider : IProxyConfigProvider, IConfigChangeListener, IDisposable
{
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;
    private readonly ConfigChecks _checks;
    private readonly RedirectEndpoints _redirects;
    private readonly ApiClients _clients;
    private readonly CorsRules _corsRules;
    private readonly MockResponses _mocks;
    private readonly StoredRoutes? _stored;
    private readonly ILogger _log;
    private readonly InMemoryConfigProvider _provider;
    private readonly IDisposable _subscription;
    private readonly object _gate = new();
    private volatile ConfigState _state;
    private CheckedConfig _accepted = CheckedConfig.Refused([]);
    private LoadedRoutes? _acceptedRoutes;
    private ConfigRefusal? _refusedAtStart;
    private bool _usesServices;

    public CheckedConfigProvider(
        IConfiguration configuration,
        IHostEnvironment environment,
        ConfigChecks checks,
        RedirectEndpoints redirects,
        ApiClients clients,
        CorsRules corsRules,
        MockResponses mocks,
        ILoggerFactory loggerFactory,
        StoredRoutes? stored = null)
    {
        _configuration = configuration;
        _environment = environment;
        _checks = checks;
        _redirects = redirects;
        _clients = clients;
        _corsRules = corsRules;
        _mocks = mocks;
        _stored = stored;
        _log = loggerFactory.CreateLogger("Gateway.Config");

        lock (_gate)
        {
            // Subscribe before the first read, so a change during startup is not lost.
            _subscription = ChangeToken.OnChange(configuration.GetReloadToken, OnConfigurationChanged);

            var config = Read([]);
            if (config.Problems.Count > 0 && _stored?.UseCopy("The published version can't be used") == true)
            {
                _refusedAtStart = new ConfigRefusal(DateTimeOffset.UtcNow, config.Problems);
                _log.LogError("The published routes were refused. Problems:{Problems}", AsList(config.Problems));
                config = Read([]);
            }

            if (config.Problems.Count > 0)
            {
                _subscription.Dispose();
                throw new InvalidOperationException(
                    $"The gateway can't start with this configuration. Problems:{AsList(config.Problems)}");
            }

            _accepted = config;
            _acceptedRoutes = _stored?.Loaded;
            _provider = new InMemoryConfigProvider(config.Routes, config.Clusters);
            _state = new ConfigState(DateTimeOffset.UtcNow, _refusedAtStart, _acceptedRoutes);
            if (_acceptedRoutes?.Reason is { } reason)
            {
                _log.LogWarning(
                    "{Reason}, so the gateway uses {Routes}",
                    reason.TrimEnd('.'),
                    _acceptedRoutes.From == RoutesFrom.Copy ? $"its own copy of version {_acceptedRoutes.Version}" : "the route files it was deployed with");
            }
        }
    }

    public ConfigState State => _state;

    public IProxyConfig GetConfig() => _provider.GetConfig();

    private CheckedConfig Read(IReadOnlyList<RouteConfig> inUse)
    {
        var problems = _stored?.Loaded.Problems ?? DeployedFileProblems();
        if (problems.Count > 0)
        {
            // The values of a broken file are incomplete, so the rest isn't checked.
            return CheckedConfig.Refused(problems);
        }

        return _checks.Read(_configuration, inUse);
    }

    private IReadOnlyList<string> DeployedFileProblems()
    {
        var files = _environment.ContentRootFileProvider;
        var hasServices = files.GetFileInfo(ServiceList.FileName).Exists;
        if (_usesServices && !hasServices)
        {
            // A gateway may start without the list, but losing it later is an accident.
            return [$"{ServiceList.FileName} is missing."];
        }

        var problems = RouteFiles.Problems(files);
        _usesServices |= hasServices && problems.Count == 0;
        return problems;
    }

    private void OnConfigurationChanged()
    {
        lock (_gate)
        {
            try
            {
                var routes = _stored?.Loaded;
                var config = Read(_provider.GetConfig().Routes);
                if (config.Problems.Count > 0)
                {
                    Refuse(config.Problems, null);
                    return;
                }

                _accepted = config;
                _acceptedRoutes = routes;
                _refusedAtStart = null;
                _provider.Update(config.Routes, config.Clusters);
            }
            catch (Exception ex)
            {
                // Thrown from the change callback, nobody would see it.
                Refuse([ex.Message], ex);
            }
        }
    }

    private void Refuse(IReadOnlyList<string> problems, Exception? exception)
    {
        _state = _state with { Refused = new ConfigRefusal(DateTimeOffset.UtcNow, problems) };
        _log.LogError(
            exception,
            "The configuration change was refused, so the gateway keeps using the one from {InUseSince:yyyy-MM-dd HH:mm:ss} UTC. Problems:{Problems}",
            _state.InUseSince.UtcDateTime,
            AsList(problems));
    }

    private static string AsList(IReadOnlyList<string> problems) =>
        string.Concat(problems.Select(problem => $"\n- {problem}"));

    public void ConfigurationLoaded(IReadOnlyList<IProxyConfig> proxyConfigs)
    {
    }

    public void ConfigurationLoadingFailed(IProxyConfigProvider configProvider, Exception exception)
    {
    }

    public void ConfigurationApplyingFailed(IReadOnlyList<IProxyConfig> proxyConfigs, Exception exception)
    {
        var problems = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            problems.Add(current.Message);
        }

        lock (_gate)
        {
            Refuse(problems, exception);
        }
    }

    public void ConfigurationApplied(IReadOnlyList<IProxyConfig> proxyConfigs)
    {
        lock (_gate)
        {
            _redirects.Use(_accepted.Redirects);
            _clients.Use(_accepted.Clients);
            _corsRules.Use(_accepted.CorsRules);
            _mocks.Use(_accepted.Mocks);
            _state = new ConfigState(DateTimeOffset.UtcNow, _refusedAtStart, _acceptedRoutes);
            KeepCopy();
            _log.LogInformation(
                "Configuration in use: {Routes} routes, {Clusters} clusters, {Redirects} redirects, {Clients} clients, {CorsRules} CORS rules, {Mocks} mocks",
                proxyConfigs.Sum(config => config.Routes.Count),
                proxyConfigs.Sum(config => config.Clusters.Count),
                _accepted.Redirects.Count,
                _accepted.Clients.Count,
                _accepted.CorsRules.Count,
                _accepted.Mocks.Count);
        }
    }

    private void KeepCopy()
    {
        if (_acceptedRoutes is { From: RoutesFrom.Storage } routes)
        {
            _log.LogInformation("Version {Version} of the routes is in use", routes.Version);
            try
            {
                _stored?.Keep(routes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning("The gateway can't keep its own copy of the routes, so it won't start while the storage is down: {Problem}", ex.Message);
            }
        }
    }

    public void Dispose() => _subscription.Dispose();
}
