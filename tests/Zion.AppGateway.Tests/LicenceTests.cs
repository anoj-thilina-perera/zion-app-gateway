using System.Text.Json;

namespace Zion.AppGateway.Tests;

public class LicenceTests
{
    static string InOutput(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, file));

    [Fact]
    public void Every_package_the_gateway_ships_is_in_the_licence_list()
    {
        using var deps = JsonDocument.Parse(InOutput("Zion.AppGateway.deps.json"));
        var shipped = deps.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(library => library.Value.GetProperty("type").GetString() == "package")
            .Select(library => library.Name.Split('/')[0])
            .ToList();
        var listed = InOutput("THIRD-PARTY-NOTICES.txt").Split('\n').Select(line => line.Trim()).ToHashSet();

        Assert.Contains("Yarp.ReverseProxy", shipped);
        // A new package? Check its licence and add its name to THIRD-PARTY-NOTICES.txt.
        Assert.Empty(shipped.Where(package => !listed.Contains(package)));
    }

    [Fact]
    public void The_gateways_own_licence_goes_along() => Assert.StartsWith("MIT License", InOutput("LICENSE"));
}
