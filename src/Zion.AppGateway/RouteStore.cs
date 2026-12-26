using System.Globalization;
using System.Text.Json;

namespace Zion.AppGateway;

/// <summary>A published version of the route files. Published and Note are for people only.</summary>
public sealed record RouteVersion(string Name, DateTimeOffset? Published, string? Note);

/// <summary>
/// Versions of the route files in a folder:
/// <list type="bullet">
/// <item>versions/0007/ holds one version of the route files and the service list. It never changes after it was published.</item>
/// <item>The file "current" names the version in use. To roll back, it names an older one.</item>
/// <item>audit/ holds a record of every change, see <see cref="AuditLog"/>.</item>
/// </list>
/// All are written under another name first and then renamed, so a gateway never reads half a version.
/// </summary>
public sealed class RouteStore(string folder)
{
    private const string AboutFile = "version.json";

    private readonly string _versions = Path.Combine(folder, "versions");
    private readonly string _current = Path.Combine(folder, "current");

    public string Folder => folder;

    public AuditLog Audit { get; } = new(Path.Combine(folder, "audit"));

    /// <summary>The version in use, or null when nothing was published yet.</summary>
    /// <exception cref="IOException">The folder is missing or can't be read.</exception>
    public string? Current()
    {
        ThrowWhenGone();
        string name;
        try
        {
            name = File.ReadAllText(_current).Trim();
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        // The name becomes part of a path, so nothing else may be in it.
        return IsName(name) ? name : throw new IOException($"{_current} must hold a version number such as 0007.");
    }

    /// <summary>Without this check, a share that isn't connected looks like a folder without versions or records.</summary>
    /// <exception cref="DirectoryNotFoundException">The folder is missing or can't be reached.</exception>
    public void ThrowWhenGone()
    {
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"The folder {folder} is missing or can't be reached.");
        }
    }

    /// <summary>All files of a version, read completely before anything is done with them.</summary>
    /// <exception cref="IOException">The version or one of its files is missing or can't be read.</exception>
    public IReadOnlyDictionary<string, byte[]> Read(string version) => ReadFiles(FolderOf(version));

    public static IReadOnlyDictionary<string, byte[]> ReadFiles(string folder) =>
        RouteFiles.AllNames
            .Where(name => RouteFiles.Names.Contains(name) || File.Exists(Path.Combine(folder, name)))
            .ToDictionary(name => name, name => File.ReadAllBytes(Path.Combine(folder, name)));

    /// <summary>All versions, the newest first.</summary>
    public IReadOnlyList<RouteVersion> Versions() => Names().OrderByDescending(int.Parse).Select(About).ToList();

    /// <summary>Stores the files as a new version. It's in use only after <see cref="Use"/>.</summary>
    public string Add(IReadOnlyDictionary<string, byte[]> files, string? note)
    {
        for (var number = 0; ;)
        {
            number = Names().Select(int.Parse).Append(number).Max() + 1;
            var name = NameOf(number);
            try
            {
                Write(name, files, note);
                return name;
            }
            catch (IOException) when (Directory.Exists(FolderOf(name)))
            {
                // Somebody else published at the same moment and took the number, so try the next one.
            }
        }
    }

    public void Use(string version)
    {
        if (!Directory.Exists(FolderOf(version)))
        {
            throw new DirectoryNotFoundException($"There's no version {version} in {folder}.");
        }

        var temporary = $"{_current}.{Guid.NewGuid():N}";
        File.WriteAllText(temporary, version);
        File.Move(temporary, _current, overwrite: true);
    }

    /// <summary>"7" and "0007" are the same version.</summary>
    public static string? ParseName(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ? NameOf(number) : null;

    private static string NameOf(int number) => number.ToString("D4", CultureInfo.InvariantCulture);

    private static bool IsName(string text) => ParseName(text) == text;

    private string FolderOf(string version) => Path.Combine(_versions, version);

    private IEnumerable<string> Names() =>
        Directory.Exists(_versions)
            ? Directory.EnumerateDirectories(_versions).Select(path => Path.GetFileName(path)).Where(IsName).ToList()
            : [];

    private void Write(string name, IReadOnlyDictionary<string, byte[]> files, string? note)
    {
        var temporary = Path.Combine(_versions, $"new-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(temporary);
            foreach (var (file, content) in files)
            {
                File.WriteAllBytes(Path.Combine(temporary, file), content);
            }

            File.WriteAllText(
                Path.Combine(temporary, AboutFile),
                JsonSerializer.Serialize(new { Published = DateTimeOffset.UtcNow, Note = note }));
            Directory.Move(temporary, FolderOf(name));
        }
        catch when (Directory.Exists(temporary))
        {
            Directory.Delete(temporary, recursive: true);
            throw;
        }
    }

    private RouteVersion About(string name)
    {
        try
        {
            using var about = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(FolderOf(name), AboutFile)));
            return new RouteVersion(
                name, about.RootElement.GetProperty("Published").GetDateTimeOffset(), about.RootElement.GetProperty("Note").GetString());
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Only the files count. Somebody may have copied them here by hand.
            return new RouteVersion(name, null, null);
        }
    }
}
