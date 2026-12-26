using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.TestSupport;

// Native listeners assert mechanisms independently of an OTel SDK/exporter.
public sealed class MessagingTelemetryProbe : IDisposable
{
    private readonly ActivityListener _activities;
    private readonly MeterListener _measurements = new();
    public ConcurrentQueue<Activity> Spans { get; } = new();
    public ConcurrentQueue<ActivityLink> SamplingLinks { get; } = new();
    public ConcurrentQueue<(
        string Instrument,
        string Operation,
        string Result,
        double Value
    )> Metrics { get; } = new();

    public MessagingTelemetryProbe(
        ActivitySamplingResult sampling = ActivitySamplingResult.AllDataAndRecorded
    )
    {
        _activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Gloaming.Messaging",
            Sample = (ref ActivityCreationOptions<ActivityContext> creation) =>
            {
                if (creation.Links is not null)
                    foreach (var link in creation.Links)
                        SamplingLinks.Enqueue(link);

                return sampling;
            },
            ActivityStopped = Spans.Enqueue,
        };
        ActivitySource.AddActivityListener(_activities);
        _measurements.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "Gloaming.Messaging")
                listener.EnableMeasurementEvents(instrument);
        };
        _measurements.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) => Capture(instrument, value, tags)
        );
        _measurements.SetMeasurementEventCallback<double>(
            (instrument, value, tags, _) => Capture(instrument, value, tags)
        );
        _measurements.Start();
    }

    private void Capture(
        Instrument instrument,
        double value,
        ReadOnlySpan<KeyValuePair<string, object?>> tags
    )
    {
        // The mechanism deliberately emits no message/tenant IDs as metric dimensions.
        Assert.Equal(2, tags.Length);
        string operation = "",
            result = "";
        foreach (var tag in tags)
        {
            if (tag.Key == "messaging.operation.name")
                operation = (string)tag.Value!;
            else if (tag.Key == "gloaming.messaging.result")
                result = (string)tag.Value!;
            else
                Assert.Fail("Unexpected unbounded metric dimension: " + tag.Key);
        }

        Metrics.Enqueue((instrument.Name, operation, result, value));
    }

    public void Dispose()
    {
        _activities.Dispose();
        _measurements.Dispose();
    }
}

public sealed class ContextLogger<T> : ILogger<T>
{
    public ConcurrentQueue<(ActivityContext Context, Exception? Failure)> Errors { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        if (logLevel == LogLevel.Error)
            Errors.Enqueue((Activity.Current?.Context ?? default, exception));
    }
}
