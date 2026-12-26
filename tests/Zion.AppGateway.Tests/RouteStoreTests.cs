using System.Text;

namespace Zion.AppGateway.Tests;

public sealed class RouteStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "zion-routestore-" + Guid.NewGuid().ToString("N"));

    public RouteStoreTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void Current_is_null_for_an_empty_folder() => Assert.Null(new RouteStore(_folder).Current());

    [Fact]
    public void Current_throws_for_a_missing_folder() =>
        Assert.Throws<DirectoryNotFoundException>(() => new RouteStore(Path.Combine(_folder, "missing")).Current());

    [Theory]
    [InlineData("../../etc", null)]
    [InlineData("7", null)]
    [InlineData("abc", null)]
    [InlineData("", null)]
    [InlineData("0000", null)]
    [InlineData("-001", null)]
    [InlineData("0007\n", "0007")]
    public void Current_accepts_only_a_version_name(string text, string? expected)
    {
        File.WriteAllText(Path.Combine(_folder, "current"), text);
        var store = new RouteStore(_folder);
        if (expected is null)
        {
            Assert.Throws<IOException>(() => store.Current());
        }
        else
        {
            Assert.Equal(expected, store.Current());
        }
    }

    [Fact]
    public void Add_numbers_versions_without_switching_to_them()
    {
        var store = new RouteStore(_folder);
        Assert.Equal("0001", store.Add(Files([1], [2]), null));
        Assert.Null(store.Current());
        Assert.Equal("0002", store.Add(Files([3], [4]), "second"));
        Assert.Null(store.Current());
    }

    [Fact]
    public void Use_switches_current_and_refuses_a_missing_version()
    {
        var store = new RouteStore(_folder);
        store.Add(Files([1], [2]), null);
        store.Add(Files([1], [2]), null);

        store.Use("0001");
        Assert.Equal("0001", store.Current());
        store.Use("0002");
        Assert.Equal("0002", store.Current());

        Assert.ThrowsAny<IOException>(() => store.Use("0003"));
        Assert.Equal("0002", store.Current());
    }

    [Fact]
    public void Read_returns_the_exact_bytes()
    {
        var store = new RouteStore(_folder);
        var files = Files([0, 1, 255], [2, 3, 128]);
        store.Add(files, null);

        var read = store.Read("0001");

        AssertBytes(files[RouteFiles.Names[0]], read[RouteFiles.Names[0]]);
        AssertBytes(files[RouteFiles.Names[1]], read[RouteFiles.Names[1]]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Read_throws_when_a_file_is_missing(int missing)
    {
        var store = new RouteStore(_folder);
        store.Add(Files([1], [2]), null);
        File.Delete(Path.Combine(_folder, "versions", "0001", RouteFiles.Names[missing]));

        Assert.ThrowsAny<IOException>(() => store.Read("0001"));
    }

    [Fact]
    public async Task Versions_published_at_the_same_moment_all_get_their_own_number()
    {
        var names = new string[80];
        using var start = new Barrier(4);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(first => Task.Factory.StartNew(
            () =>
            {
                start.SignalAndWait();
                for (var i = first; i < names.Length; i += 4)
                {
                    names[i] = new RouteStore(_folder).Add(Files([(byte)i], [(byte)(i + 100)]), null);
                }
            },
            TaskCreationOptions.LongRunning)));

        Assert.Equal(names.Length, names.Distinct().Count());
        for (var i = 0; i < names.Length; i++)
        {
            var files = new RouteStore(_folder).Read(names[i]);
            AssertBytes([(byte)i], files[RouteFiles.Names[0]]);
            AssertBytes([(byte)(i + 100)], files[RouteFiles.Names[1]]);
        }

        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_folder, "versions"), "new-*"));
    }

    [Fact]
    public void Versions_are_newest_first_and_carry_the_note_and_date()
    {
        WriteVersion("9999", """{"Published":"2026-01-02T03:04:05Z","Note":"older"}""");
        WriteVersion("10000", """{"Published":"2026-02-03T04:05:06Z","Note":"newer"}""");

        var versions = new RouteStore(_folder).Versions();

        Assert.Equal(new[] { "10000", "9999" }, versions.Select(version => version.Name));
        Assert.Equal(new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero), versions[0].Published!.Value);
        Assert.Equal("newer", versions[0].Note);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), versions[1].Published!.Value);
        Assert.Equal("older", versions[1].Note);
    }

    [Fact]
    public void Versions_have_no_note_or_date_without_good_version_json()
    {
        WriteVersion("0001", null);
        WriteVersion("0002", "{ broken");

        var versions = new RouteStore(_folder).Versions();

        Assert.Equal(new[] { "0002", "0001" }, versions.Select(version => version.Name));
        Assert.All(versions, version =>
        {
            Assert.Null(version.Published);
            Assert.Null(version.Note);
        });
    }

    [Theory]
    [InlineData("7", "0007")]
    [InlineData("0007", "0007")]
    [InlineData("12345", "12345")]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("1.5", null)]
    [InlineData("../1", null)]
    [InlineData(" 7", null)]
    [InlineData("", null)]
    public void ParseName_accepts_only_a_positive_whole_number(string text, string? expected) =>
        Assert.Equal(expected, RouteStore.ParseName(text));

    private void WriteVersion(string name, string? about)
    {
        var folder = Path.Combine(_folder, "versions", name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, RouteFiles.Names[0]), "{}");
        File.WriteAllText(Path.Combine(folder, RouteFiles.Names[1]), "{}");
        if (about is not null)
        {
            File.WriteAllText(Path.Combine(folder, "version.json"), about);
        }
    }

    private static Dictionary<string, byte[]> Files(byte[] dev, byte[] qa) => new()
    {
        [RouteFiles.Names[0]] = dev,
        [RouteFiles.Names[1]] = qa,
    };

    private static void AssertBytes(byte[] expected, byte[] actual) =>
        Assert.True(expected.AsSpan().SequenceEqual(actual));
}
