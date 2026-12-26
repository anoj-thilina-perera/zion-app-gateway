using System.Text;

namespace Zion.AppGateway.Tests;

public sealed class RouteChangesTests
{
    private const string Services = "services.json";
    private const string Dev = "routes.dev.json";
    private const string Qa = "routes.qa.json";

    private static Dictionary<string, byte[]> Version(string file, string json) =>
        new() { [file] = Encoding.UTF8.GetBytes(json) };

    private static Dictionary<string, byte[]> Versions(params (string File, string Json)[] files) =>
        files.ToDictionary(item => item.File, item => Encoding.UTF8.GetBytes(item.Json));

    private static List<RouteChange> Between(string before, string after, string file = Dev) =>
        RouteChanges.Between(Version(file, before), Version(file, after)).ToList();

    private static string Wrap(string kind, string items) => kind switch
    {
        "service" => "{\"Services\":{" + items + "}}",
        "route" => "{\"ReverseProxy\":{\"Routes\":{" + items + "}}}",
        "cluster" => "{\"ReverseProxy\":{\"Clusters\":{" + items + "}}}",
        "redirect" => "{\"Redirects\":{" + items + "}}",
        "client" => "{\"Clients\":{" + items + "}}",
        "CORS rule" => "{\"Cors\":{" + items + "}}",
        "mock" => "{\"Mocks\":{" + items + "}}",
        _ => "{" + items + "}",
    };

    [Theory]
    [InlineData("service", "services.json")]
    [InlineData("route", "routes.dev.json")]
    [InlineData("cluster", "routes.dev.json")]
    [InlineData("redirect", "routes.dev.json")]
    [InlineData("client", "routes.dev.json")]
    [InlineData("CORS rule", "routes.dev.json")]
    [InlineData("mock", "routes.dev.json")]
    [InlineData("setting", "routes.dev.json")]
    public void Every_kind_reports_added_removed_and_changed(string kind, string file)
    {
        var before = Wrap(kind, """ "Kept": {"v": 1}, "Same": {"v": 1}, "Old": {"v": 1} """);
        var after = Wrap(kind, """ "New": {"v": 1}, "Same": {"v": 2}, "Kept": {"v": 1} """);

        Assert.Equal(
            [new RouteChange(file, kind, "New", "added"), new RouteChange(file, kind, "Same", "changed"), new RouteChange(file, kind, "Old", "removed")],
            Between(before, after, file));
    }

    [Fact]
    public void Equal_files_give_nothing()
    {
        Assert.Empty(RouteChanges.Between(Version(Services, """{"Services":{}}"""), Version(Services, """{"Services":{}}""")));
        Assert.Empty(RouteChanges.Between(Version(Dev, "not json"), Version(Dev, "not json")));
    }

    [Fact]
    public void Files_are_reported_in_route_file_order_and_other_keys_are_ignored()
    {
        var before = Versions((Qa, """{"Gateway":1}"""), ("other.txt", "a"), (Dev, """{"Gateway":1}"""), (Services, """{"Gateway":1}"""));
        var after = Versions((Qa, """{"Gateway":2}"""), ("other.txt", "b"), (Dev, """{"Gateway":2}"""), (Services, """{"Gateway":2}"""));

        Assert.Equal(
            [new RouteChange(Services, "setting", "Gateway", "changed"), new RouteChange(Dev, "setting", "Gateway", "changed"), new RouteChange(Qa, "setting", "Gateway", "changed")],
            RouteChanges.Between(before, after));
    }

    [Fact]
    public void Sections_come_in_order_then_settings_with_new_items_before_removed_ones()
    {
        var before = """
            {
              "Mocks": {"old": {"v": 1}},
              "Gateway": {"v": 1},
              "Redirects": {"old": {"v": 1}},
              "ReverseProxy": {"Clusters": {"c-old": {"v": 1}, "c": {"v": 1}}, "Routes": {"r-old": {"v": 1}, "r": {"v": 1}}},
              "Cors": {"cors-old": {"v": 1}}
            }
            """;
        var after = """
            {
              "Gateway": {"v": 2},
              "Clients": {"new-client": {"v": 1}},
              "Mocks": {"new-mock": {"v": 1}},
              "ReverseProxy": {"Routes": {"r": {"v": 2}, "new-r": {"v": 1}}, "Other": {"v": 1}, "Clusters": {"c": {"v": 2}}},
              "Redirects": {"new": {"v": 1}}
            }
            """;

        Assert.Equal(
            [
                new RouteChange(Dev, "route", "r", "changed"), new RouteChange(Dev, "route", "new-r", "added"), new RouteChange(Dev, "route", "r-old", "removed"),
                new RouteChange(Dev, "cluster", "c", "changed"), new RouteChange(Dev, "cluster", "c-old", "removed"),
                new RouteChange(Dev, "redirect", "new", "added"), new RouteChange(Dev, "redirect", "old", "removed"),
                new RouteChange(Dev, "client", "new-client", "added"),
                new RouteChange(Dev, "CORS rule", "cors-old", "removed"),
                new RouteChange(Dev, "mock", "new-mock", "added"), new RouteChange(Dev, "mock", "old", "removed"),
                new RouteChange(Dev, "setting", "Gateway", "changed"), new RouteChange(Dev, "setting", "ReverseProxy:Other", "added"),
            ],
            Between(before, after));
    }

    [Fact]
    public void Names_ignore_case_changed_name_comes_from_the_new_file_and_removed_from_the_old()
    {
        var before = """{"reverseproxy":{"routes":{"SHOP":{"v":1},"OLD":{"v":1}}}}""";
        var after = """{"ReverseProxy":{"Routes":{"shop":{"v":2},"New":{"v":1}}}}""";

        Assert.Equal(
            [new RouteChange(Dev, "route", "shop", "changed"), new RouteChange(Dev, "route", "New", "added"), new RouteChange(Dev, "route", "OLD", "removed")],
            Between(before, after));
    }

    [Fact]
    public void A_name_that_differs_only_in_case_is_no_change()
    {
        var before = """{"Redirects":{"Old":{"v":1}}}""";
        var after = """{"Redirects":{"old":{"v":1}}}""";

        Assert.Equal([new RouteChange(Dev, "file", Dev, "layout")], Between(before, after));
    }

    [Fact]
    public void Comments_trailing_commas_and_a_byte_order_mark_are_accepted()
    {
        var before = Encoding.UTF8.GetBytes("\uFEFF" + """
            {
              // A comment
              "ReverseProxy": {"Routes": {"a": {"v": 1,},},},
            }
            """);
        var after = Encoding.UTF8.GetBytes("\uFEFF" + """
            {
              "ReverseProxy": {"Routes": {"a": {"v": 2,},},},
            }
            """);

        Assert.Equal(
            [new RouteChange(Dev, "route", "a", "changed")],
            RouteChanges.Between(new Dictionary<string, byte[]> { [Dev] = before }, new Dictionary<string, byte[]> { [Dev] = after }));
    }

    [Theory]
    [InlineData("\"text\"")]
    [InlineData("[1, 2]")]
    public void A_section_that_is_no_object_any_more_is_a_setting_and_its_entries_are_gone(string value)
    {
        var before = """{"Redirects":{"a":{"v":1}}}""";
        var after = $$"""{"Redirects":{{value}}}""";

        Assert.Equal(
            [new RouteChange(Dev, "redirect", "a", "removed"), new RouteChange(Dev, "setting", "Redirects", "added")],
            Between(before, after));
    }

    [Fact]
    public void Settings_use_top_level_names_and_reverse_proxy_names()
    {
        var before = """{"Gateway":{"v":1},"ReverseProxy":{"Other":1,"Routes":{}}}""";
        var after = """{"Gateway":{"v":2},"ReverseProxy":{"Other":2,"Routes":{}}}""";

        Assert.Equal(
            [new RouteChange(Dev, "setting", "Gateway", "changed"), new RouteChange(Dev, "setting", "ReverseProxy:Other", "changed")],
            Between(before, after));
    }

    [Fact]
    public void A_section_added_as_an_object_reports_its_items()
    {
        var before = """{}""";
        var after = """{"Redirects":{"a":{"v":1}}}""";

        Assert.Equal([new RouteChange(Dev, "redirect", "a", "added")], Between(before, after));
    }

    [Fact]
    public void A_file_on_one_side_only_reports_its_items_or_the_file()
    {
        var none = new Dictionary<string, byte[]>();
        var route = """{"ReverseProxy":{"Routes":{"a":{"v":1}}}}""";
        var empty = """{"ReverseProxy":{"Routes":{},"Clusters":{}}}""";

        Assert.Equal([new RouteChange(Qa, "route", "a", "added")], RouteChanges.Between(none, Version(Qa, route)));
        Assert.Equal([new RouteChange(Qa, "route", "a", "removed")], RouteChanges.Between(Version(Qa, route), none));
        Assert.Equal([new RouteChange(Qa, "file", Qa, "added")], RouteChanges.Between(none, Version(Qa, empty)));
        Assert.Equal([new RouteChange(Qa, "file", Qa, "removed")], RouteChanges.Between(Version(Qa, """{}"""), none));
    }

    [Fact]
    public void Different_bytes_with_no_item_difference_are_layout()
    {
        var before = """{"Gateway":{"v":1}}""";
        var after = """
            // A comment
            {"Gateway": {"v": 1},}
            """;

        Assert.Equal([new RouteChange(Dev, "file", Dev, "layout")], Between(before, after));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("""{"Gateway":{"x":1,"x":2}}""")]
    public void A_damaged_file_is_reported_as_changed_file(string damaged)
    {
        Assert.Equal([new RouteChange(Dev, "file", Dev, "changed")], Between("""{"Gateway":{"v":1}}""", damaged));
    }

    [Fact]
    public void Values_from_the_files_are_never_in_the_result()
    {
        const string Hash = "sha256-very-secret-hash";
        const string Address = "https://internal.example.com";
        var before = "{\"ReverseProxy\":{\"Clusters\":{\"a\":{\"Address\":\"" + Address + "\"},\"old\":{\"Hash\":\"" + Hash + "\"}}},\"Gateway\":{\"Hash\":\"" + Hash + "\"}}";
        var after = "{\"ReverseProxy\":{\"Clusters\":{\"a\":{\"Address\":\"" + Address + "/other\"},\"new\":{\"Hash\":\"" + Hash + "\"}}},\"Gateway\":{\"Hash\":\"other\"}}";
        var changes = Between(before, after);
        var text = string.Join("\n", changes);
        Assert.NotEmpty(changes);
        Assert.DoesNotContain(Hash, text);
        Assert.DoesNotContain(Address, text);
    }
}
