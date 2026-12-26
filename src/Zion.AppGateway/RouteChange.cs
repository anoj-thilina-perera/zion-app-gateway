namespace Zion.AppGateway;

/// <summary>One difference between two versions of the route files. It has names only, never values.</summary>
/// <param name="Kind">service, route, cluster, redirect, client, CORS rule, mock, setting, or file for a file as a whole.</param>
/// <param name="What">added, removed or changed. For a file also "layout": only comments or spaces differ.</param>
public sealed record RouteChange(string File, string Kind, string Name, string What);
