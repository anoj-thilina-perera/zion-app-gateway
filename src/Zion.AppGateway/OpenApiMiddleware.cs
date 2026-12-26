using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Net.Http.Headers;
using Yarp.ReverseProxy.Model;

namespace Zion.AppGateway;

/// <summary>
/// Points a route's OpenAPI document at the gateway, and keeps compression or conditional requests
/// from changing it. Tokens and API keys were already checked, because this is a normal routed request.
/// </summary>
public sealed class OpenApiMiddleware(RequestDelegate next)
{
    private const int MaxBytes = 5 * 1024 * 1024;

    public async Task InvokeAsync(HttpContext context)
    {
        var route = context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config;
        var openApi = route?.Metadata?.GetValueOrDefault(GatewayConfigFilter.OpenApiKey);
        var publicPath = route is null ? null : ApiDocs.PublicPath(route);
        if (!HttpMethods.IsGet(context.Request.Method)
            || string.IsNullOrEmpty(openApi)
            || publicPath is null
            || !string.Equals(context.Request.Path.Value, publicPath + openApi, StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var requestHeaders = context.Request.Headers;
        requestHeaders.Remove(HeaderNames.AcceptEncoding);
        requestHeaders.Remove(HeaderNames.Range);
        foreach (var name in requestHeaders.Keys.Where(name => name.StartsWith("If-", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            requestHeaders.Remove(name);
        }

        var original = context.Response.Body;
        var buffer = new BufferStream(original, MaxBytes);
        context.Response.Body = buffer;
        try
        {
            await next(context);
        }
        catch
        {
            context.Response.Body = original;
            throw;
        }

        context.Response.Body = original;
        if (buffer.Overflowed)
        {
            return;
        }

        var body = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK && Rewrite(body, publicPath, out var rewritten))
        {
            var responseHeaders = context.Response.Headers;
            responseHeaders.Remove(HeaderNames.ContentLength);
            responseHeaders.Remove(HeaderNames.ETag);
            responseHeaders.Remove(HeaderNames.LastModified);
            await original.WriteAsync(rewritten, context.RequestAborted);
        }
        else if (body.Length > 0)
        {
            // Writing nothing would still start the answer, and the gateway's own error page couldn't follow.
            await original.WriteAsync(body, context.RequestAborted);
        }
    }

    private static bool Rewrite(byte[] body, string basePath, out byte[] rewritten)
    {
        rewritten = body;
        try
        {
            if (JsonNode.Parse(body) is not JsonObject doc)
            {
                return false;
            }
            if (doc.ContainsKey("openapi"))
            {
                doc["servers"] = new JsonArray(new JsonObject { ["url"] = basePath.Length == 0 ? "/" : basePath });
            }
            else if (doc.ContainsKey("swagger"))
            {
                doc["basePath"] = basePath.Length == 0 ? "/" : basePath;
                doc.Remove("host");
                doc.Remove("schemes");
            }
            else
            {
                return false;
            }
            rewritten = Encoding.UTF8.GetBytes(doc.ToJsonString());
            return true;
        }
        // An ArgumentException means that a property is there twice.
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Keeps the answer in memory until it is known to be small, then sends it on unchanged.</summary>
    private sealed class BufferStream(Stream inner, int limit) : Stream
    {
        private readonly MemoryStream _buffer = new();
        public bool Overflowed { get; private set; }
        public byte[] ToArray() => _buffer.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { if (Overflowed) inner.Flush(); }
        public override Task FlushAsync(CancellationToken token) => Overflowed ? inner.FlushAsync(token) : Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            if (Overflowed)
            {
                await inner.WriteAsync(data, token);
                return;
            }
            if (_buffer.Length + data.Length <= limit)
            {
                await _buffer.WriteAsync(data, token);
                return;
            }
            Overflowed = true;
            if (_buffer.Length > 0)
            {
                await inner.WriteAsync(_buffer.GetBuffer().AsMemory(0, (int)_buffer.Length), token);
                _buffer.SetLength(0);
            }
            await inner.WriteAsync(data, token);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    }
}
