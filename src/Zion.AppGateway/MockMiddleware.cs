using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>Answers requests on routes with Metadata "Mock". Their backend never gets them.</summary>
public sealed class MockMiddleware(RequestDelegate next, MockResponses mocks)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var route = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config;
        var name = route?.Metadata?.GetValueOrDefault(GatewayConfigFilter.MockKey);
        if (name is null)
        {
            await next(context);
            return;
        }

        var mock = mocks.Find(name);
        if (mock is null)
        {
            // When a change is applied, YARP uses the new route a moment before its mock response
            // is here, and the backend must not get a request that should have been mocked.
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        context.Response.StatusCode = mock.Status;
        foreach (var header in mock.Headers)
        {
            context.Response.Headers[header.Key] = header.Value;
        }

        if (mock.Body.Length > 0)
        {
            context.Response.ContentLength = mock.Body.Length;
            await context.Response.Body.WriteAsync(mock.Body, context.RequestAborted);
        }
    }
}
