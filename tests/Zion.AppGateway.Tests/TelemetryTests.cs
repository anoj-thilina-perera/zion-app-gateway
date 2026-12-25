using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Zion.AppGateway.Tests;

public sealed class TelemetryTests
{
    [Fact]
    public async Task Application_insights_gets_the_path_but_not_the_query_string()
    {
        var previousStatsbeat = Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_STATSBEAT_DISABLED");
        var previousSampler = Environment.GetEnvironmentVariable("OTEL_TRACES_SAMPLER");
        var previousSamplerArg = Environment.GetEnvironmentVariable("OTEL_TRACES_SAMPLER_ARG");
        Environment.SetEnvironmentVariable("APPLICATIONINSIGHTS_STATSBEAT_DISABLED", "true");
        Environment.SetEnvironmentVariable("OTEL_TRACES_SAMPLER", "microsoft.fixed_percentage");
        Environment.SetEnvironmentVariable("OTEL_TRACES_SAMPLER_ARG", "1.0");

        var received = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var fakeApp = builder.Build();
        ((IApplicationBuilder)fakeApp).Run(async ctx =>
        {
            using var buffer = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(buffer);
            buffer.Position = 0;
            Stream body = buffer;
            if (ctx.Request.Headers.ContentEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                body = new GZipStream(buffer, CompressionMode.Decompress);
            }

            using var reader = new StreamReader(body, Encoding.UTF8);
            received.Enqueue(await reader.ReadToEndAsync());
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"itemsReceived":1,"itemsAccepted":1,"errors":[]}""");
        });
        await fakeApp.StartAsync();
        var fake = fakeApp.Urls.First() + "/";

        try
        {
            var factory = new BehaviourGatewayFactory("http://127.0.0.1:1/")
                .WithWebHostBuilder(b => b.UseSetting(
                    "APPLICATIONINSIGHTS_CONNECTION_STRING",
                    $"InstrumentationKey=00000000-0000-0000-0000-000000000001;IngestionEndpoint={fake};LiveEndpoint={fake}"));
            var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

            await client.GetAsync("/shop/api/telemetry?access_token=TELEMETRY-SECRET");
            await factory.DisposeAsync();

            // Disposing sends what is left. Wait for the request itself: its log line can arrive first.
            const string url = "\"url\":\"http://localhost/shop/api/telemetry";
            for (var i = 0; i < 100 && !received.Any(s => s.Contains(url, StringComparison.Ordinal)); i++)
            {
                await Task.Delay(50);
            }

            var text = string.Join("\n", received);
            Assert.Contains(url + "\"", text);
            Assert.DoesNotContain("TELEMETRY-SECRET", text);
        }
        finally
        {
            await fakeApp.DisposeAsync();
            Environment.SetEnvironmentVariable("APPLICATIONINSIGHTS_STATSBEAT_DISABLED", previousStatsbeat);
            Environment.SetEnvironmentVariable("OTEL_TRACES_SAMPLER", previousSampler);
            Environment.SetEnvironmentVariable("OTEL_TRACES_SAMPLER_ARG", previousSamplerArg);
        }
    }
}
