using System.Globalization;

namespace Zion.AppGateway;

/// <summary>
/// Publishes route files to the storage and rolls back. The files are checked first, with the same
/// checks and settings as in the running gateway.
/// </summary>
public static class RouteCommands
{
    public const string Publish = "publish-routes";
    public const string Use = "use-routes";
    public const string List = "list-routes";

    public static bool Has(string[] args) => args is [Publish or Use or List, ..];

    /// <returns>The exit code: 0 when it worked.</returns>
    public static int Run(string[] args, StoredRoutes? routes, IConfiguration configuration, ConfigChecks checks, TextWriter output)
    {
        if (routes is null)
        {
            output.WriteLine($"Set {StoredRoutes.FolderSetting} to the folder for the versions first.");
            return 1;
        }

        var words = args.Skip(1).TakeWhile(word => !word.StartsWith("--", StringComparison.Ordinal)).ToArray();
        try
        {
            switch (args[0], words)
            {
                case (List, []):
                    ShowVersions(routes.Store, output);
                    return 0;

                case (Publish, [var folder, ..]) when words.Length <= 2:
                    var files = RouteStore.ReadFiles(folder);
                    if (routes.Loaded.Files.ContainsKey(ServiceList.FileName) && !files.ContainsKey(ServiceList.FileName))
                    {
                        output.WriteLine($"Nothing was changed, because {folder} has no {ServiceList.FileName}, so the routes of all services would be gone. If that is right, add one with \"Services\": {{}}.");
                        return 1;
                    }

                    if (!IsUsable(LoadedRoutes.Read(RoutesFrom.Deployment, null, files), routes, configuration, checks, output))
                    {
                        return 1;
                    }

                    var added = routes.Store.Add(files, words.ElementAtOrDefault(1)?.ReplaceLineEndings(" "));
                    return Switch(routes, added, output);

                case (Use, [var text]) when RouteStore.ParseName(text) is { } version:
                    var older = LoadedRoutes.Read(RoutesFrom.Storage, version, routes.Store.Read(version));
                    return IsUsable(older, routes, configuration, checks, output) ? Switch(routes, version, output) : 1;

                default:
                    output.WriteLine($"""
                        Use one of these:
                          {Publish} <folder with {string.Join(", ", RouteFiles.AllNames)}> ["<note>"]
                          {Use} <version>
                          {List}
                        """);
                    return 1;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            output.WriteLine(ex.Message);
            return 1;
        }
    }

    private static bool IsUsable(LoadedRoutes candidate, StoredRoutes routes, IConfiguration configuration, ConfigChecks checks, TextWriter output)
    {
        // Compared with the version in use, like in the running gateway, to notice an environment that got lost.
        var inUse = routes.Loaded.Problems.Count == 0 ? checks.Read(configuration, []).Routes : [];
        routes.Try(candidate);
        var problems = candidate.Problems.Count > 0 ? candidate.Problems : checks.Read(configuration, inUse).Problems;
        if (problems.Count == 0)
        {
            return true;
        }

        output.WriteLine("Nothing was changed, because these routes can't be used:");
        foreach (var problem in problems)
        {
            output.WriteLine($"- {problem}");
        }

        return false;
    }

    private static int Switch(StoredRoutes routes, string version, TextWriter output)
    {
        routes.Store.Use(version);
        output.WriteLine($"Version {version} is published. Running gateways use it within about {routes.Interval.TotalSeconds:0} seconds.");
        return 0;
    }

    private static void ShowVersions(RouteStore store, TextWriter output)
    {
        var current = store.Current();
        var versions = store.Versions();
        foreach (var version in versions)
        {
            var published = version.Published?.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) ?? "unknown date";
            output.WriteLine($"{(version.Name == current ? "*" : " ")} {version.Name}  {published}  {version.Note}".TrimEnd());
        }

        output.WriteLine(versions.Count == 0 ? $"Nothing is published in {store.Folder}." : "* = in use");
    }
}
