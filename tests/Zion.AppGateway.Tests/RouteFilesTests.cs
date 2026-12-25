using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;

namespace Zion.AppGateway.Tests;

public sealed class RouteFilesTests
{
    private const string SameRoute =
        "{\"ReverseProxy\":{\"Routes\":{\"shop\":{\"ClusterId\":\"shop-api\",\"Match\":{\"Path\":\"/shop/{**catch-all}\"}}}}}";

    private static IConfiguration Read(string dev, string qa = "{}")
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "routes.dev.json"), dev);
            File.WriteAllText(Path.Combine(folder.FullName, "routes.qa.json"), qa);
            return new ConfigurationBuilder().SetBasePath(folder.FullName).AddRouteFiles().Build();
        }
        finally
        {
            folder.Delete(true);
        }
    }

    private static IReadOnlyList<string> Problems(string dev, string qa)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "routes.dev.json"), dev);
            File.WriteAllText(Path.Combine(folder.FullName, "routes.qa.json"), qa);
            using var files = new PhysicalFileProvider(folder.FullName);
            return RouteFiles.Problems(files);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public void Same_route_name_with_different_contents_is_refused()
    {
        var problems = Problems(
            "{\"ReverseProxy\":{\"Routes\":{\"shop\":{\"ClusterId\":\"a\"}}}}",
            "{\"ReverseProxy\":{\"Routes\":{\"shop\":{\"ClusterId\":\"b\"}}}}");

        Assert.Equal(
            ["Route 'shop' is in routes.dev.json and in routes.qa.json, so one would replace the other. Give each its own name."],
            problems);
    }

    [Fact]
    public void Same_cluster_name_with_different_contents_is_refused()
    {
        var problems = Problems(
            "{\"ReverseProxy\":{\"Clusters\":{\"shop\":{\"Destinations\":{\"d1\":{\"Address\":\"https://a.example.com/\"}}}}}}",
            "{\"ReverseProxy\":{\"Clusters\":{\"shop\":{\"Destinations\":{\"d1\":{\"Address\":\"https://b.example.com/\"}}}}}}");

        Assert.Equal(
            ["Cluster 'shop' is in routes.dev.json and in routes.qa.json, so one would replace the other. Give each its own name."],
            problems);
    }

    [Fact]
    public void Same_redirect_name_with_different_contents_is_refused()
    {
        var problems = Problems(
            "{\"Redirects\":{\"old\":{\"Path\":\"/old\",\"Target\":\"/new\"}}}",
            "{\"Redirects\":{\"old\":{\"Path\":\"/old\",\"Target\":\"/other\"}}}");

        Assert.Equal(
            ["Redirect 'old' is in routes.dev.json and in routes.qa.json, so one would replace the other. Give each its own name."],
            problems);
    }

    [Fact]
    public void Same_redirect_name_in_another_case_is_refused()
    {
        var problems = Problems(
            "{\"Redirects\":{\"old\":{\"Path\":\"/old\",\"Target\":\"/new\"}}}",
            "{\"Redirects\":{\"OLD\":{\"Path\":\"/old\",\"Target\":\"/other\"}}}");

        Assert.Equal(
            ["Redirect 'old' is in routes.dev.json and in routes.qa.json, so one would replace the other. Give each its own name."],
            problems);
    }

    [Fact]
    public void Same_client_name_with_different_contents_is_refused()
    {
        var problems = Problems(
            "{\"Clients\":{\"mobile\":{\"Keys\":[\"a\"]}}}",
            "{\"Clients\":{\"mobile\":{\"Keys\":[\"b\"]}}}");

        Assert.Equal(
            ["Client 'mobile' is in routes.dev.json and in routes.qa.json, so one would replace the other. Give each its own name."],
            problems);
    }

    [Fact]
    public void Same_cors_rule_name_with_different_contents_is_refused()
    {
        var problems = Problems(
            "{\"Cors\":{\"web\":{\"Origins\":[\"https://a.example.com\"]}}}",
            "{\"Cors\":{\"web\":{\"Origins\":[\"https://b.example.com\"]}}}");

        Assert.Equal(
            ["CORS rule 'web' is in routes.dev.json and in routes.qa.json, so one would replace the other. Give each its own name."],
            problems);
    }

    [Fact]
    public void Same_contents_in_both_files_are_fine()
    {
        Assert.Empty(Problems(SameRoute, SameRoute));
    }

    [Fact]
    public void Different_names_are_fine()
    {
        var problems = Problems(
            "{\"ReverseProxy\":{\"Routes\":{\"shop\":{\"ClusterId\":\"a\"}}}}",
            "{\"ReverseProxy\":{\"Routes\":{\"other\":{\"ClusterId\":\"b\"}}}}");

        Assert.Empty(problems);
    }

    [Fact]
    public void Mock_body_written_as_json_arrives_as_one_text_with_all_types_kept()
    {
        var configuration = Read(
            """
            {
              "Mocks": {
                "a": {
                  "Body": { "id": 1, "price": 1.50, "big": 12345678901234567890, "ok": true, "none": null, "list": [], "name": "é<b>", "Id": "other case" }
                }
              }
            }
            """);

        Assert.Equal(
            "{\"id\":1,\"price\":1.50,\"big\":12345678901234567890,\"ok\":true,\"none\":null,\"list\":[],\"name\":\"é<b>\",\"Id\":\"other case\"}",
            configuration["Mocks:a:Body"]);
    }

    [Fact]
    public void Mock_body_types_are_kept_or_left_as_text()
    {
        var configuration = Read(
            """
            {
              "Mocks": {
                "list": { "Body": [1, "x", { "a": true }] },
                "number": { "Body": 42 },
                "flag": { "Body": true },
                "text": { "Body": "  keep this exactly\n" },
                "none": { "Body": null }
              }
            }
            """);

        Assert.Equal("[1,\"x\",{\"a\":true}]", configuration["Mocks:list:Body"]);
        Assert.Equal("42", configuration["Mocks:number:Body"]);
        Assert.Equal("true", configuration["Mocks:flag:Body"]);
        Assert.Equal("  keep this exactly\n", configuration["Mocks:text:Body"]);
        Assert.Null(configuration["Mocks:none:Body"]);
    }

    [Fact]
    public void Lower_case_names_comments_and_trailing_commas_work()
    {
        var configuration = Read(
            """
            {
              // A mock with another case in its names.
              "mocks": {
                "a": {
                  "body": { "x": 1, },
                },
              },
            }
            """);

        Assert.Equal("{\"x\":1}", configuration["Mocks:a:Body"]);
    }

    [Fact]
    public void Route_next_to_a_mock_is_read_as_before()
    {
        var configuration = Read(
            """
            {
              "Mocks": {
                "a": { "Body": { "id": 1 } }
              },
              "ReverseProxy": {
                "Routes": {
                  "shop": { "ClusterId": "shop-api", "Match": { "Path": "/shop/{**catch-all}" } }
                }
              }
            }
            """);

        Assert.Equal("shop-api", configuration["ReverseProxy:Routes:shop:ClusterId"]);
        Assert.Equal("/shop/{**catch-all}", configuration["ReverseProxy:Routes:shop:Match:Path"]);
        Assert.Equal("{\"id\":1}", configuration["Mocks:a:Body"]);
    }

    [Fact]
    public void Same_mock_with_other_white_space_in_the_body_is_fine()
    {
        var problems = Problems(
            "{\"Mocks\":{\"a\":{\"Body\":{\"id\":1}}}}",
            "{\n  \"Mocks\": {\n    \"a\": {\n      \"Body\": { \"id\": 1 }\n    }\n  }\n}");

        Assert.Empty(problems);
    }

    [Fact]
    public void Names_in_a_body_that_differ_only_in_case_are_fine()
    {
        Assert.Empty(Problems("{\"Mocks\":{\"a\":{\"Body\":{\"id\":1,\"Id\":2}}}}", "{}"));
    }

    [Fact]
    public void Same_mock_with_another_body_is_refused()
    {
        var problems = Problems(
            "{\"Mocks\":{\"a\":{\"Body\":{\"id\":1}}}}",
            "{\"Mocks\":{\"a\":{\"Body\":{\"id\":2}}}}");

        Assert.Equal(
            ["Mock 'a' is in routes.dev.json and in routes.qa.json, so one would replace the other. Give each its own name."],
            problems);
    }

    [Fact]
    public void Broken_json_inside_a_body_is_reported_with_its_line_number()
    {
        var dev = "{\n  \"Mocks\": {\n    \"a\": {\n      \"Body\": { \"id\": }\n    }\n  }\n}";

        var problems = Problems(dev, "{}");

        Assert.StartsWith("routes.dev.json is not valid JSON, line 4:", Assert.Single(problems));
    }
}
