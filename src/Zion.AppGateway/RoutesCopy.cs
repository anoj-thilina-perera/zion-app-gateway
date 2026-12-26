using System.Text.Json;

namespace Zion.AppGateway;

/// <summary>
/// The gateway's own copy of the last version it used. It's a single file that is replaced in one step,
/// because on App Service several gateway instances can share the folder.
/// </summary>
public sealed class RoutesCopy(string folder)
{
    private readonly string _file = Path.Combine(folder, "last-used-routes.json");

    /// <summary>Null when there's no copy, or none that can be read.</summary>
    public (string Version, IReadOnlyDictionary<string, byte[]> Files)? Read()
    {
        try
        {
            return JsonSerializer.Deserialize<Content>(File.ReadAllBytes(_file)) is { Version: { } version, Files: { } files }
                ? (version, files)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Write(string version, IReadOnlyDictionary<string, byte[]> files)
    {
        Directory.CreateDirectory(folder);
        var temporary = $"{_file}.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(new Content(version, files.ToDictionary())));
            File.Move(temporary, _file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private sealed record Content(string? Version, Dictionary<string, byte[]>? Files);
}
