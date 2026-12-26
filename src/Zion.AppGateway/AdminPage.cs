using System.Reflection;

namespace Zion.AppGateway;

/// <summary>
/// The admin page at /gateway/admin. Its files are inside the program, and only the data needs the key,
/// so the page can ask for it. Routes can't have a path under /gateway. <see cref="AdminEditing"/> has
/// the part that changes something.
/// </summary>
public static class AdminPage
{
    public const string Path = "/gateway/admin";

    public static readonly IResult NoSuchVersion = Error((StatusCodes.Status404NotFound, "This version doesn't exist."));

    private const string VersionPath = "versions/";
    private const string BackupPath = "/backup";

    /// <summary>Exact paths, because a route for every path would get one such as "/healthz//".</summary>
    private static readonly string[] AlsoOnAdminHost = ["/gateway/status", "/gateway/status/", "/healthz", "/healthz/"];

    /// <summary>A network share that hangs would otherwise block the page.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly Dictionary<string, (string Type, string Text)> Files = new()
    {
        [""] = ("text/html", Read("admin.html").Replace("{{logo}}", Logo.DataUri)),
        ["admin.css"] = ("text/css", Read("admin.css")),
        ["admin.js"] = ("text/javascript", Read("admin.js")),
        ["editor.js"] = ("text/javascript", Read("editor.js")),
        ["draft.js"] = ("text/javascript", Read("draft.js")),
        ["audit.js"] = ("text/javascript", Read("audit.js")),
        ["requests.js"] = ("text/javascript", Read("requests.js")),
        ["backup.js"] = ("text/javascript", Read("backup.js")),
    };

    /// <summary>
    /// With Gateway:AdminHost, that host name has only the page, the status page and the health check.
    /// This runs before a route is picked, so not even a route for every path is reachable there.
    /// </summary>
    public static void Reserve(WebApplication app, AdminAccess access)
    {
        if (access.Host is null)
        {
            return;
        }

        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (!access.IsAdminHost(context) || path.StartsWithSegments(Path)
                || AlsoOnAdminHost.Contains(path.Value, StringComparer.OrdinalIgnoreCase))
            {
                await next();
            }
            else if (path == "/")
            {
                context.Response.Redirect(Path);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
            }
        });
    }

    public static void Map(WebApplication app, AdminAccess access)
    {
        // One endpoint for everything under the path, also for what doesn't exist. Otherwise a route for
        // every path would send that to a backend, together with the key. It's a RequestDelegate, because
        // .NET builds the other kind again with every change of the routes.
        RequestDelegate answer = async context =>
        {
            Protect(context.Response.Headers);
            await (await ResultAsync(context, access)).ExecuteAsync(context);
        };
        app.Map(Path + "/{**rest}", answer);
    }

    private static async Task<IResult> ResultAsync(HttpContext context, AdminAccess access)
    {
        var refusal = access.Refusal(context);
        if (refusal is { Status: StatusCodes.Status404NotFound })
        {
            return Error(refusal.Value);
        }

        var path = context.GetRouteValue("rest") as string ?? "";
        var edits = AdminEditing.Handles(context.Request.Method, path);
        var clears = HttpMethods.IsPost(context.Request.Method) && path == "requests/clear";
        if (!edits && !clears && !HttpMethods.IsGet(context.Request.Method))
        {
            return Results.NotFound();
        }

        if (!edits && Files.TryGetValue(path, out var file))
        {
            return Results.Text(file.Text, file.Type + "; charset=utf-8");
        }

        if (refusal is not null)
        {
            return Error(refusal.Value);
        }

        if (edits)
        {
            return await AdminEditing.AnswerAsync(context, access, path);
        }

        var data = context.RequestServices.GetRequiredService<AdminData>();
        if (clears)
        {
            return ClearRequests(context, access, data);
        }

        return path switch
        {
            "data" => Results.Json(data.Overview()),
            "requests" => Results.Json(data.Requests()),
            "versions" => await FromStorageAsync(() => Results.Json(data.Versions())),
            "audit" => await AuditAsync(data, context.Request.Query["before"]),
            _ when path.StartsWith(VersionPath, StringComparison.Ordinal) && path.EndsWith(BackupPath, StringComparison.Ordinal) =>
                await FromStorageAsync(() => BackupFile(context, access, data, path[VersionPath.Length..^BackupPath.Length])),
            _ when path.StartsWith(VersionPath, StringComparison.Ordinal) =>
                await FromStorageAsync(() => data.Version(path[VersionPath.Length..]) is { } found ? Results.Json(found) : NoSuchVersion),
            _ => Results.NotFound(),
        };
    }

    /// <summary>It needs no host name of its own like editing does, because it changes no route.</summary>
    private static IResult ClearRequests(HttpContext context, AdminAccess access, AdminData data)
    {
        if (access.RefusalWithoutKey(context) is { } refusal)
        {
            return Error(refusal);
        }

        data.ClearRequests();
        Logger(context).LogInformation("The list of recent requests was cleared on the admin page by {Who}", access.Who(context));
        return Results.Json(new { });
    }

    private static IResult BackupFile(HttpContext context, AdminAccess access, AdminData data, string version)
    {
        try
        {
            if (data.BackupOf(version) is not { } backup)
            {
                return NoSuchVersion;
            }

            Logger(context).LogInformation("A backup of version {Version} was downloaded on the admin page by {Who}", version, access.Who(context));
            return Results.Bytes(backup.ToJson(), "application/json");
        }
        catch (FormatException ex)
        {
            return Error((StatusCodes.Status422UnprocessableEntity, ex.Message));
        }
    }

    private static Task<IResult> AuditAsync(AdminData data, string? olderThan) =>
        FromStorageAsync(() => Results.Json(data.Audit(olderThan)));

    private static void Protect(IHeaderDictionary headers)
    {
        headers.CacheControl = "no-store";
        headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";

        // An app on the same address that opens this page gets no hold on its window.
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
    }

    public static ILogger Logger(HttpContext context) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Gateway.Config");

    /// <summary>For work with the published versions, which may be on a network share.</summary>
    public static async Task<IResult> FromStorageAsync(Func<IResult> work)
    {
        try
        {
            return await Task.Run(work).WaitAsync(Patience);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            var reason = ex is TimeoutException ? $"It didn't answer within {Patience.TotalSeconds:0} seconds." : ex.Message;
            return Error((StatusCodes.Status503ServiceUnavailable, $"The folder with the published versions can't be used. {reason}"));
        }
    }

    public static IResult Error((int Status, string Text) error) =>
        Results.Json(new { error = error.Text }, statusCode: error.Status);

    private static string Read(string file)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(file)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
