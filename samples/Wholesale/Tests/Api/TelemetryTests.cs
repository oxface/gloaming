using System.Diagnostics;
using System.Net;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Gloaming.Samples.Wholesale.Tests.Api;

// Protects: the sample host's native telemetry for a catalog request and its database calls.
[Collection("Native telemetry")]
public sealed class TelemetryTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogRequest_SucceedingOrFailing_TracesItsDatabaseCallUnderTheRequest(
        bool databaseFault
    )
    {
        var activities = new List<Activity>();
        var logs = new List<LogRecord>();
        var metrics = new List<Metric>();
        await using var app = await ApiHost.StartAsync(postgres, configureHost: builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.ConfigureOpenTelemetryTracerProvider(tracing =>
                    tracing.AddInMemoryExporter(activities)
                );
                services.ConfigureOpenTelemetryMeterProvider(meter =>
                    meter.AddInMemoryExporter(metrics)
                );
            });
            builder.ConfigureLogging(logging =>
                logging.AddOpenTelemetry(options => options.AddInMemoryExporter(logs))
            );
        });
        if (databaseFault)
            await app.ExecuteAsync(
                "ALTER TABLE inventory.stock_availability RENAME TO unavailable_stock"
            );
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/organizations/north-supply/catalog", Token);
        Assert.Equal(
            databaseFault ? HttpStatusCode.InternalServerError : HttpStatusCode.OK,
            response.StatusCode
        );
        // The test server answers before the host ends the request's activity.
        await Wait.EventuallyAsync(
            _ =>
                Task.FromResult(
                    activities.ToArray().Any(activity => activity is { Kind: ActivityKind.Server })
                ),
            TimeSpan.FromSeconds(30),
            Token
        );
        Assert.True(app.Services.GetRequiredService<TracerProvider>().ForceFlush());
        Assert.True(app.Services.GetRequiredService<MeterProvider>().ForceFlush());
        Activity request = Assert.Single(activities, activity =>
            activity.Kind == ActivityKind.Server
            && Equals(activity.GetTagItem("http.route"), "/organizations/{organization}/catalog")
        );
        Assert.Contains(activities, activity =>
            activity.Source.Name == "Npgsql"
            && activity.Kind == ActivityKind.Client
            && activity.TraceId == request.TraceId
            && activity.ParentSpanId == request.SpanId
        );
        Assert.Contains(metrics, metric => metric.Name == "http.server.request.duration");
        if (databaseFault)
        {
            Assert.Equal(ActivityStatusCode.Error, request.Status);
            Assert.Contains(activities, activity =>
                activity.Source.Name == "Npgsql"
                && activity.TraceId == request.TraceId
                && activity.Status == ActivityStatusCode.Error
            );
            Assert.Contains(logs, log =>
                log.TraceId == request.TraceId && log.LogLevel == LogLevel.Error
            );
        }
    }
}
