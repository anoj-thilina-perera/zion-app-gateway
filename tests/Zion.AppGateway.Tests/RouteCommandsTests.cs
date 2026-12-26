using System.Diagnostics;

namespace Zion.AppGateway.Tests;

public sealed class RouteCommandsTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "zion-routecommands-" + Guid.NewGuid().ToString("N"));

    public RouteCommandsTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Storage => Path.Combine(_temp, "storage");

    [Fact]
    public async Task Publish_good_files_creates_the_storage_and_first_version()
    {
        var candidate = WriteCandidate("good", RouteFile("dev"), RouteFile("qa"));
        Assert.False(Directory.Exists(Storage));

        var result = await RunAsync(Storage, RouteCommands.Publish, candidate, "first note");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Version 0001 is published", result.Output);
        Assert.True(Directory.Exists(Storage));
        var store = new RouteStore(Storage);
        Assert.Equal("0001", store.Current());
        Assert.Equal("first note", Assert.Single(store.Versions()).Note);
    }

    [Fact]
    public async Task Publish_refuses_invalid_json_and_a_route_with_an_unknown_cluster()
    {
        var good = await RunAsync(Storage, RouteCommands.Publish, WriteCandidate("good", RouteFile("dev"), RouteFile("qa")));
        Assert.Equal(0, good.ExitCode);
        var store = new RouteStore(Storage);
        Assert.Equal("0001", store.Current());

        var invalidJson = await RunAsync(Storage, RouteCommands.Publish, WriteCandidate("bad-json", RouteFile("dev"), "{ broken"));
        Assert.Equal(1, invalidJson.ExitCode);
        Assert.Contains("routes.qa.json", invalidJson.Output);
        Assert.Contains("not valid JSON", invalidJson.Output);

        var unknownCluster = await RunAsync(Storage, RouteCommands.Publish,
            WriteCandidate("unknown-cluster", RouteFile("dev", cluster: "ghost-cluster"), RouteFile("qa")));
        Assert.Equal(1, unknownCluster.ExitCode);
        Assert.Contains("dev-api", unknownCluster.Output);
        Assert.Contains("ghost-cluster", unknownCluster.Output);
        Assert.Contains("doesn't exist", unknownCluster.Output);

        Assert.Equal("0001", store.Current());
        Assert.Equal(new[] { "0001" }, store.Versions().Select(version => version.Name));
    }

    [Fact]
    public async Task Publish_refuses_a_qa_file_whose_routes_are_gone()
    {
        var good = await RunAsync(Storage, RouteCommands.Publish, WriteCandidate("good", RouteFile("dev"), RouteFile("qa")));
        Assert.Equal(0, good.ExitCode);

        var result = await RunAsync(Storage, RouteCommands.Publish,
            WriteCandidate("no-qa", RouteFile("dev"), "{}"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("environment 'qa'", result.Output);
        var store = new RouteStore(Storage);
        Assert.Equal("0001", store.Current());
        Assert.Single(store.Versions());
    }

    [Fact]
    public async Task Publish_a_missing_folder_fails_without_a_stack_trace()
    {
        Directory.CreateDirectory(Storage);

        var result = await RunAsync(Storage, RouteCommands.Publish, Path.Combine(_temp, "missing"));

        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain("   at ", result.Output);
    }

    [Fact]
    public async Task Use_switches_version_and_refuses_a_missing_one()
    {
        SeedTwoVersions("0002");

        var switched = await RunAsync(Storage, RouteCommands.Use, "1");
        Assert.Equal(0, switched.ExitCode);
        Assert.Equal("0001", new RouteStore(Storage).Current());

        var missing = await RunAsync(Storage, RouteCommands.Use, "9");
        Assert.Equal(1, missing.ExitCode);
        Assert.Equal("0001", new RouteStore(Storage).Current());
    }

    [Fact]
    public async Task Use_refuses_a_version_whose_files_are_invalid()
    {
        SeedTwoVersions("0002");
        File.WriteAllText(Path.Combine(Storage, "versions", "0001", RouteFiles.Names[1]), "{ broken");

        var result = await RunAsync(Storage, RouteCommands.Use, "1");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("routes.qa.json", result.Output);
        Assert.Equal("0002", new RouteStore(Storage).Current());
    }

    [Fact]
    public async Task List_marks_the_version_in_use_and_shows_notes()
    {
        SeedTwoVersions("0001");

        var result = await RunAsync(Storage, RouteCommands.List);

        Assert.Equal(0, result.ExitCode);
        var lines = result.Output.Split('\n');
        Assert.Contains(lines, line => line.StartsWith("* 0001") && line.Contains("first note"));
        Assert.Contains(lines, line => line.StartsWith("  0002") && line.Contains("second note"));
    }

    [Fact]
    public async Task Every_command_without_a_routes_folder_asks_for_the_setting()
    {
        foreach (var args in new[]
        {
            new[] { RouteCommands.Publish, "candidate" },
            new[] { RouteCommands.Use, "1" },
            new[] { RouteCommands.List },
        })
        {
            var result = await RunAsync(null, args);
            Assert.Equal(1, result.ExitCode);
            Assert.Contains("Gateway:RoutesFolder", result.Output);
        }
    }

    [Fact]
    public async Task Unknown_command_use_prints_the_three_commands()
    {
        foreach (var args in new[]
        {
            new[] { RouteCommands.Publish },
            new[] { RouteCommands.Use, "abc" },
        })
        {
            var result = await RunAsync(_temp, args);
            Assert.Equal(1, result.ExitCode);
            Assert.Contains(RouteCommands.Publish, result.Output);
            Assert.Contains(RouteCommands.Use, result.Output);
            Assert.Contains(RouteCommands.List, result.Output);
        }
    }

    private void SeedTwoVersions(string current)
    {
        var store = new RouteStore(Storage);
        var files = RouteStore.ReadFiles(WriteCandidate("seed", RouteFile("dev"), RouteFile("qa")));
        store.Add(files, "first note");
        store.Add(files, "second note");
        store.Use(current);
    }

    private string WriteCandidate(string name, string dev, string qa)
    {
        var folder = Path.Combine(_temp, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, RouteFiles.Names[0]), dev);
        File.WriteAllText(Path.Combine(folder, RouteFiles.Names[1]), qa);
        return folder;
    }

    // Not the route files in the repo: they change, and the tests run before every deployment.
    private static string RouteFile(string environment, string? cluster = null) => $$"""
        {
          "ReverseProxy": {
            "Routes": {
              "{{environment}}-api": {
                "ClusterId": "{{cluster ?? environment}}",
                "Match": { "Path": "/shop/api/{**catch-all}" },
                "Metadata": { "Environment": "{{environment}}" }
              }
            },
            "Clusters": {
              "{{environment}}": { "Destinations": { "d1": { "Address": "https://{{environment}}.example.com/" } } }
            }
          }
        }
        """;

    private async Task<(int ExitCode, string Output)> RunAsync(string? routesFolder, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = WriteCandidate("deployed", RouteFile("dev"), RouteFile("qa")),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(typeof(StoredRoutes).Assembly.Location);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        if (routesFolder is null)
        {
            start.Environment.Remove("Gateway__RoutesFolder");
        }
        else
        {
            start.Environment["Gateway__RoutesFolder"] = routesFolder;
        }

        start.Environment["Gateway__RoutesCopyFolder"] = Path.Combine(_temp, "copy");
        start.Environment["DOTNET_ENVIRONMENT"] = "Development";

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{string.Join(' ', args)} did not finish within 60 seconds.");
        }

        var text = await output + await errors;
        return (process.ExitCode, text);
    }
}
