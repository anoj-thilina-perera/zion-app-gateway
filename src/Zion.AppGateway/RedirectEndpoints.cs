using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Primitives;

namespace Zion.AppGateway;

/// <summary>Answers the redirect rules through ASP.NET Core routing, next to the routes of YARP.</summary>
public sealed class RedirectEndpoints : EndpointDataSource
{
    private readonly object _gate = new();
    private CancellationTokenSource _changeToken = new();
    private volatile IReadOnlyList<RedirectRule> _rules = [];
    private volatile IReadOnlyList<Endpoint> _endpoints = [];

    public IReadOnlyList<RedirectRule> Rules => _rules;

    public override IReadOnlyList<Endpoint> Endpoints => _endpoints;

    public override IChangeToken GetChangeToken()
    {
        lock (_gate)
        {
            return new CancellationChangeToken(_changeToken.Token);
        }
    }

    /// <summary>Replaces all rules.</summary>
    public void Use(IReadOnlyList<RedirectRule> rules)
    {
        var endpoints = rules.Select(Build).ToList();
        CancellationTokenSource old;
        lock (_gate)
        {
            old = _changeToken;
            _changeToken = new CancellationTokenSource();
            _rules = rules;
            _endpoints = endpoints;
        }

        old.Cancel();
        old.Dispose();
    }

    private static Endpoint Build(RedirectRule rule)
    {
        var builder = new RouteEndpointBuilder(
            context =>
            {
                var rest = context.GetRouteValue("catch-all") as string;
                context.Response.StatusCode = rule.Status;
                context.Response.Headers.Location = rule.Location(rest, context.Request.QueryString);
                return Task.CompletedTask;
            },
            RoutePatternFactory.Parse(rule.Path),
            0)
        {
            DisplayName = $"Redirect {rule.Id}",
        };
        builder.Metadata.Add(rule);
        if (rule.Host is not null)
        {
            builder.Metadata.Add(new HostAttribute(rule.Host));
        }

        return builder.Build();
    }
}
