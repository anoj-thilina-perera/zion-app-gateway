using Microsoft.Extensions.Primitives;
using Yarp.ReverseProxy.Configuration;

namespace Zion.AppGateway;

/// <summary>Since when the configuration is in use, and the change that was refused after that, if any.</summary>
public sealed record ConfigState(DateTimeOffset InUseSince, ConfigRefusal? Refused);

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
    private readonly ILogger _log;
    private readonly InMemoryConfigProvider _provider;
    private readonly IDisposable _subscription;
    private readonly object _gate = new();
    private volatile ConfigState _state;
    private CheckedConfig _accepted = CheckedConfig.Refused([]);

    public CheckedConfigProvider(
        IConfiguration configuration,
        IHostEnvironment environment,
        ConfigChecks checks,
        RedirectEndpoints redirects,
        ApiClients clients,
        CorsRules corsRules,
        MockResponses mocks,
        ILoggerFactory loggerFactory)
    {
        _configuration = configuration;
        _environment = environment;
        _checks = checks;
        _redirects = redirects;
        _clients = clients;
        _corsRules = corsRules;
        _mocks = mocks;
        _log = loggerFactory.CreateLogger("Gateway.Config");

        lock (_gate)
        {
            // Subscribe before the first read, so a change during startup is not lost.
            _subscription = ChangeToken.OnChange(configuration.GetReloadToken, OnConfigurationChanged);

            var config = Read([]);
            if (config.Problems.Count > 0)
            {
                _subscription.Dispose();
                throw new InvalidOperationException(
                    $"The gateway can't start with this configuration. Problems:{AsList(config.Problems)}");
            }

            _accepted = config;
            _provider = new InMemoryConfigProvider(config.Routes, config.Clusters);
            _state = new ConfigState(DateTimeOffset.UtcNow, null);
        }
    }

    public ConfigState State => _state;

    public IProxyConfig GetConfig() => _provider.GetConfig();

    private CheckedConfig Read(IReadOnlyList<RouteConfig> inUse)
    {
        var problems = RouteFiles.Problems(_environment.ContentRootFileProvider);
        if (problems.Count > 0)
        {
            // The values of a broken file are incomplete, so the rest isn't checked.
            return CheckedConfig.Refused(problems);
        }

        return _checks.Read(_configuration, inUse);
    }

    private void OnConfigurationChanged()
    {
        lock (_gate)
        {
            try
            {
                var config = Read(_provider.GetConfig().Routes);
                if (config.Problems.Count > 0)
                {
                    Refuse(config.Problems, null);
                    return;
                }

                _accepted = config;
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
            _state = new ConfigState(DateTimeOffset.UtcNow, null);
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

    public void Dispose() => _subscription.Dispose();
}
