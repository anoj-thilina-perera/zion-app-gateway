using System.Text;
using System.Text.Json;

namespace Zion.AppGateway;

/// <summary>
/// The part of the admin page that changes something: it hands out the files, checks changed ones and
/// publishes them as a new version. The admin key was checked before, see <see cref="AdminPage"/>.
/// </summary>
public static class AdminEditing
{
    private const int MaxBytes = 5 * 1024 * 1024;

    private static readonly (int, string) WrongForm = (StatusCodes.Status400BadRequest, "The request has the wrong form.");

    public static bool Handles(string method, string path) =>
        HttpMethods.IsGet(method) ? path == "files" : HttpMethods.IsPost(method) && path is "check" or "versions" or "use";

    public static async Task<IResult> AnswerAsync(HttpContext context, AdminAccess access, string path)
    {
        var publisher = context.RequestServices.GetService<RoutePublisher>();
        if (access.EditingIsOff(hasStorage: publisher is not null) is { } reason)
        {
            return AdminPage.Error((StatusCodes.Status403Forbidden, reason));
        }

        if (access.RefusalWithoutKey(context) is { } refusal)
        {
            return AdminPage.Error(refusal);
        }

        if (path == "files")
        {
            return await AdminPage.FromStorageAsync(() => FilesOf(publisher!.Start()));
        }

        if (context.Request.ContentLength is > MaxBytes)
        {
            return AdminPage.Error((StatusCodes.Status413PayloadTooLarge, "The files are too large."));
        }

        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            return Read(body.RootElement, path) is not { } request
                ? AdminPage.Error(WrongForm)
                : await AdminPage.FromStorageAsync(Work(request, path, publisher!, Log(context, access)));
        }
        catch (JsonException)
        {
            return AdminPage.Error(WrongForm);
        }
    }

    private static Func<IResult> Work(Request request, string path, RoutePublisher publisher, Action<string, string?> log) => path switch
    {
        "check" => () => Results.Json(new { Problems = publisher.Problems(request.Files!) }),
        "versions" => () => ResultOf(
            publisher.Publish(request.Files!, request.Note, new Basis(request.After)), log, "Version {Version} was published on the admin page by {Who}"),
        _ => () => Use(request.Version!, new Basis(request.After), publisher, log),
    };

    private static IResult Use(string version, Basis basis, RoutePublisher publisher, Action<string, string?> log)
    {
        // The name becomes part of a path, so nothing else may be in it.
        if (RouteStore.ParseName(version) != version)
        {
            return AdminPage.NoSuchVersion;
        }

        try
        {
            return ResultOf(publisher.Use(version, basis), log, "Version {Version} was chosen on the admin page by {Who}");
        }
        catch (DirectoryNotFoundException) when (publisher.HasStorage)
        {
            return AdminPage.NoSuchVersion;
        }
    }

    private static IResult ResultOf(PublishResult result, Action<string, string?> log, string message)
    {
        if (result.IsOutdated)
        {
            return AdminPage.Error((StatusCodes.Status409Conflict, result.Version is null
                ? "Nothing is published any more. Load the files again before you publish."
                : $"Version {result.Version} was published in the meantime. Load it before you publish."));
        }

        if (result.Problems.Count > 0)
        {
            return Results.Json(
                new { Error = "Nothing was changed, because these routes can't be used.", result.Problems },
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        log(message, result.Version);
        return Results.Json(new { result.Version });
    }

    /// <summary>Reads the request first, because slow storage may outlive it.</summary>
    private static Action<string, string?> Log(HttpContext context, AdminAccess access)
    {
        var who = access.Who(context);
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Gateway.Config");
        return (message, version) => logger.LogInformation(message, version, who);
    }

    /// <summary>Some editors put a byte order mark in front, which isn't part of the text.</summary>
    private static IResult FilesOf((string? Version, IReadOnlyDictionary<string, byte[]> Files) start) => Results.Json(new
    {
        start.Version,
        Files = start.Files.ToDictionary(file => file.Key, file => Encoding.UTF8.GetString(file.Value).TrimStart('\uFEFF')),
    });

    /// <summary>What a request asks for, or null when something is missing or wrong in it.</summary>
    private static Request? Read(JsonElement body, string path)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var request = new Request();
        if (path != "check" && !IsText(body, "after", out request.After))
        {
            return null;
        }

        if (path == "use")
        {
            return IsText(body, "version", out request.Version) && request.Version is not null ? request : null;
        }

        request.Files = FilesIn(body);
        return request.Files is not null && (path == "check" || IsText(body, "note", out request.Note)) ? request : null;
    }

    /// <summary>Only the known names, so nothing in a request ever becomes the name of a file.</summary>
    private static Dictionary<string, byte[]>? FilesIn(JsonElement body)
    {
        if (!body.TryGetProperty("files", out var given) || given.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var files = new Dictionary<string, byte[]>();
        foreach (var file in given.EnumerateObject())
        {
            if (!RouteFiles.AllNames.Contains(file.Name) || !IsText(given, file.Name, out var text) || text is null)
            {
                return null;
            }

            files[file.Name] = Encoding.UTF8.GetBytes(text);
        }

        return RouteFiles.Names.All(files.ContainsKey) ? files : null;
    }

    /// <summary>Whether it's there as a text or as null.</summary>
    private static bool IsText(JsonElement body, string name, out string? text)
    {
        text = null;
        if (!body.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            return false;
        }

        try
        {
            text = value.GetString();
            return true;
        }
        catch (InvalidOperationException)
        {
            // Half a character, such as "\ud83d" alone.
            return false;
        }
    }

    private sealed class Request
    {
        public string? After;
        public string? Note;
        public string? Version;
        public Dictionary<string, byte[]>? Files;
    }
}
