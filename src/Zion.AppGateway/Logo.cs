using System.Reflection;

namespace Zion.AppGateway;

/// <summary>
/// The logo of the gateway's own pages. It's inside the pages, because the error page can't rely on
/// another request, and the admin page allows no pictures from its address, which apps may share.
/// </summary>
public static class Logo
{
    public static readonly string DataUri = "data:image/svg+xml;base64," + Convert.ToBase64String(Read());

    /// <summary>The tab icon of a page.</summary>
    public static readonly string IconLink = $"""<link rel="icon" type="image/svg+xml" href="{DataUri}">""";

    private static byte[] Read()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.svg")!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
