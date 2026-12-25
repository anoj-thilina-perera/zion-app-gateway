using Microsoft.Extensions.FileProviders;

namespace Zion.AppGateway.Tests;

public sealed class RouteFilesTests
{
    private const string SameRoute =
        "{\"ReverseProxy\":{\"Routes\":{\"shop\":{\"ClusterId\":\"shop-api\",\"Match\":{\"Path\":\"/shop/{**catch-all}\"}}}}}";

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
}
