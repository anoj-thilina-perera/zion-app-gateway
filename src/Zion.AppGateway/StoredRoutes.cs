using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Zion.AppGateway;

/// <summary>Where the route files that were read last come from.</summary>
public enum RoutesFrom
{
    Storage,

    /// <summary>The gateway's own copy of the last version it used.</summary>
    Copy,

    /// <summary>The files next to the program, because nothing was published yet.</summary>
    Deployment,
}

/// <summary>The route files that were read last. Problems says why they can't be used, if so.</summary>
public sealed record LoadedRoutes(
    RoutesFrom From,
    string? Version,
    IReadOnlyDictionary<string, byte[]> Files,
    IDictionary<string, string?> Values,
    IReadOnlyList<string> Problems)
{
    /// <summary>For the log: why it isn't the current version from the storage.</summary>
    public string? Reason { get; init; }

    public static LoadedRoutes Read(RoutesFrom from, string? version, IReadOnlyDictionary<string, byte[]> files)
    {
        var (values, problems) = RouteFiles.Load(name => files.TryGetValue(name, out var content) ? new MemoryStream(content) : null);
        return new LoadedRoutes(from, version, files, values, problems);
    }
}

/// <summary>
/// Takes the routes from a <see cref="RouteStore"/> instead of the deployed files, so a change needs no
/// deployment. All files are taken over together. <see cref="RoutePublisher"/> writes them. The gateway keeps its own
/// copy of the last version it used, so it can start when the storage is down or its version is broken.
/// </summary>
public sealed class StoredRoutes : ConfigurationProvider, IConfigurationSource
{
    public const string FolderSetting = "Gateway:RoutesFolder";
    /// <summary>For a new installation where nobody can make the folder by hand, such as an image on App Service.</summary>
    public const string CreateSetting = "Gateway:CreateRoutesFolder";
    public const string CopySetting = "Gateway:RoutesCopyFolder";
    public const string SecondsSetting = "Gateway:RoutesCheckSeconds";

    /// <summary>A network share that hangs would otherwise block the start for minutes.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly RoutesCopy? _copy;
    private readonly string _deployment;
    private readonly bool _create;
    private readonly object _refreshing = new();
    private string? _seen;

    private StoredRoutes(RouteStore store, RoutesCopy? copy, TimeSpan interval, string deployment, bool create)
    {
        Store = store;
        Interval = interval;
        _copy = copy;
        _deployment = deployment;
        _create = create;
        Loaded = new LoadedRoutes(RoutesFrom.Storage, null, new Dictionary<string, byte[]>(), Data, []);
    }

    public RouteStore Store { get; }

    /// <summary>How often the gateway looks for another version.</summary>
    public TimeSpan Interval { get; }

    public LoadedRoutes Loaded { get; private set; }

    /// <summary>Whether the storage couldn't be read at the last look.</summary>
    public bool IsStorageDown { get; set; }

    /// <summary>Null when Gateway:RoutesFolder isn't set, so the gateway uses the deployed files.</summary>
    public static StoredRoutes? From(IConfiguration configuration, IHostEnvironment environment)
    {
        if (Folder(configuration, FolderSetting) is not { } folder)
        {
            return null;
        }

        var seconds = configuration[SecondsSetting] is { Length: > 0 } text ? text : "10";
        if (!int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var interval) || interval is < 1 or > 3600)
        {
            throw new InvalidOperationException($"{SecondsSetting} is '{seconds}'. Use a whole number from 1 to 3600.");
        }

        var create = false;
        if (configuration[CreateSetting] is { Length: > 0 } yesOrNo && !bool.TryParse(yesOrNo, out create))
        {
            throw new InvalidOperationException($"{CreateSetting} is '{yesOrNo}'. Use true or false.");
        }

        var copy = Folder(configuration, CopySetting) ?? DefaultCopy(folder);
        return new StoredRoutes(
            new RouteStore(folder), copy is null ? null : new RoutesCopy(copy), TimeSpan.FromSeconds(interval), environment.ContentRootPath, create);
    }

    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    /// <summary>The first read, at startup. It never throws: the problems are reported with all others.</summary>
    public override void Load()
    {
        try
        {
            var first = Task.Run(() =>
            {
                if (_create)
                {
                    Directory.CreateDirectory(Store.Folder);
                }

                return Store.Current() is { } version ? FromStorage(version) : null;
            });
            if (!first.Wait(Patience))
            {
                throw new TimeoutException($"{Store.Folder} didn't answer within {Patience.TotalSeconds:0} seconds.");
            }

            if (first.Result is { } current)
            {
                _seen = current.Version;
                Take(current);
                return;
            }

            // An empty folder is a new storage, or one that was lost when this gateway already has a copy.
            var reason = $"Nothing is published in {Store.Folder}";
            if (!UseCopy(reason))
            {
                Take(LoadedRoutes.Read(RoutesFrom.Deployment, null, RouteStore.ReadFiles(_deployment)) with { Reason = reason });
            }
        }
        catch (Exception ex)
        {
            IsStorageDown = true;
            var reason = (ex as AggregateException)?.InnerException?.Message ?? ex.Message;
            if (!UseCopy(reason))
            {
                Take(Loaded with { Problems = [$"The routes can't be read, and there's no copy of an earlier version. {reason}"] });
            }
        }
    }

    /// <summary>Goes back to the gateway's own copy. Only at startup, because it tells nobody.</summary>
    public bool UseCopy(string reason)
    {
        if (Loaded.From == RoutesFrom.Copy || _copy?.Read() is not { } copy)
        {
            return false;
        }

        Take(LoadedRoutes.Read(RoutesFrom.Copy, copy.Version, copy.Files) with { Reason = reason });
        return true;
    }

    /// <summary>Looks for another version. Whoever listens to the configuration checks it before using it.</summary>
    /// <exception cref="IOException">The storage can't be read. The next look tries again.</exception>
    public void Refresh()
    {
        // The admin page looks at once after publishing, maybe at the same moment as the watcher.
        lock (_refreshing)
        {
            var version = Store.Current();
            if (version == _seen)
            {
                return;
            }

            if (version is null)
            {
                throw new IOException($"Nothing is published in {Store.Folder} any more.");
            }

            var next = FromStorage(version);
            _seen = version;
            Take(next);
            OnReload();
        }
    }

    /// <summary>Keeps a copy of a version that is in use now.</summary>
    public void Keep(LoadedRoutes routes)
    {
        if (routes is { From: RoutesFrom.Storage, Version: { } version })
        {
            _copy?.Write(version, routes.Files);
        }
    }

    private LoadedRoutes FromStorage(string version) => LoadedRoutes.Read(RoutesFrom.Storage, version, Store.Read(version));

    private void Take(LoadedRoutes routes)
    {
        Loaded = routes;
        Data = routes.Values;
    }

    private static string? Folder(IConfiguration configuration, string setting)
    {
        var folder = configuration[setting]?.Trim();
        return string.IsNullOrEmpty(folder) ? null
            : Path.IsPathFullyQualified(folder) ? folder
            : throw new InvalidOperationException($"{setting} is '{folder}'. Use a full path, such as /home/gateway-routes.");
    }

    // Not the temporary folder: other users of the computer could put routes there.
    private static string? DefaultCopy(string folder)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(folder)))[..12];
        return local.Length == 0 ? null : Path.Combine(local, "zion-app-gateway", $"routes-{id}");
    }
}
