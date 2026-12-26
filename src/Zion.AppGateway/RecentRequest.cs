namespace Zion.AppGateway;

/// <summary>
/// A finished request for the admin page. It has no query, headers, body, IP address or user name, and the
/// path went through <see cref="PathMask"/>.
/// </summary>
/// <param name="At">When it finished, as in the log.</param>
/// <param name="Route">Null when no route matched.</param>
/// <param name="AnsweredBy">The cluster that was called, or cache, mock or gateway.</param>
/// <param name="Backend">The address that was called last.</param>
/// <param name="Client">The name of the API client.</param>
/// <param name="Error">The kind of error, never its message.</param>
/// <param name="Reference">The reference on the gateway's error page and in the log.</param>
/// <param name="TraceId">The id that the backend and Application Insights have for the same request.</param>
public sealed record RecentRequest(
    long Id,
    DateTimeOffset At,
    string Method,
    string Path,
    int Status,
    double Milliseconds,
    string? Route,
    string? Environment,
    string AnsweredBy,
    string? Backend,
    string? Client,
    string? Error,
    string Reference,
    string? TraceId);
