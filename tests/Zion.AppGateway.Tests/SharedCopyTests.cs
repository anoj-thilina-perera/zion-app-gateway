using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Zion.AppGateway.Tests;

/// <summary>On App Service all instances can share the folder for their own copy.</summary>
public sealed class SharedCopyTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("zion-copy-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Gateways_with_the_same_copy_folder_do_not_disturb_each_other()
    {
        for (var round = 1; round <= 60; round++)
        {
            // Each writes its own version, so a mix of two would be noticed.
            using var start = new Barrier(4);
            await Task.WhenAll(Enumerable.Range(1, 4).Select(number => Task.Factory.StartNew(
                () =>
                {
                    start.SignalAndWait();
                    new RoutesCopy(_folder).Write($"000{number}", Files($"files of 000{number}"));
                    Assert.NotNull(new RoutesCopy(_folder).Read());
                },
                TaskCreationOptions.LongRunning)));

            var copy = new RoutesCopy(_folder).Read();
            Assert.Equal($"files of {copy!.Value.Version}", Encoding.UTF8.GetString(copy.Value.Files["routes.qa.json"]));
        }

        Assert.Single(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"Version\": \"0001\"")]
    [InlineData("{ \"Version\": \"0001\" }")]
    [InlineData("null")]
    public void A_broken_copy_counts_as_no_copy(string content)
    {
        File.WriteAllText(Path.Combine(_folder, "last-used-routes.json"), content);

        Assert.Null(new RoutesCopy(_folder).Read());
    }

    [Fact]
    public void A_version_that_arrives_late_is_used_as_soon_as_it_is_complete()
    {
        var store = new RouteStore(Path.Combine(_folder, "store"));
        store.Use(store.Add(Files("{}"), null));
        var routes = StoredRoutes.From(Settings(store.Folder), new TestEnvironment(_folder))!;
        routes.Load();
        Assert.Equal("0001", routes.Loaded.Version);

        // A share that copies its files one by one can show "current" before the version is complete.
        var late = Directory.CreateDirectory(Path.Combine(store.Folder, "versions", "0002")).FullName;
        File.WriteAllText(Path.Combine(late, "routes.dev.json"), "{}");
        File.WriteAllText(Path.Combine(store.Folder, "current"), "0002");
        Assert.ThrowsAny<IOException>(routes.Refresh);
        Assert.Equal("0001", routes.Loaded.Version);

        File.WriteAllText(Path.Combine(late, "routes.qa.json"), "{}");
        routes.Refresh();
        Assert.Equal("0002", routes.Loaded.Version);
    }

    private static Dictionary<string, byte[]> Files(string content) =>
        RouteFiles.Names.ToDictionary(name => name, _ => Encoding.UTF8.GetBytes(content));

    private IConfiguration Settings(string store) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [StoredRoutes.FolderSetting] = store,
            [StoredRoutes.CopySetting] = Path.Combine(_folder, "copy"),
        })
        .Build();

    private sealed class TestEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
