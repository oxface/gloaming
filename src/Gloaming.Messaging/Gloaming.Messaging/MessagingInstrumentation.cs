using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace Gloaming.Messaging;

/// <summary>Names the trace and metric instrumentation of dispatch and processing
/// attempts.</summary>
/// <remarks>
/// Hosts subscribe with <see cref="ActivitySourceName"/> and <see cref="MeterName"/>, for example
/// through OpenTelemetry's <c>AddSource</c> and <c>AddMeter</c>; Gloaming adds no exporter or SDK.
/// <see cref="StorageAuthoring.OutboxDispatcher{TStore}"/> and
/// <see cref="StorageAuthoring.InboxProcessor{TStore}"/> instrument each attempt. They also
/// instrument each call for more than one message that claimed or locked any. Every database
/// package emits the same span names, attributes and metrics. The source and meter carry the
/// package version.
/// </remarks>
public static class MessagingInstrumentation
{
    /// <summary>The <see cref="ActivitySource"/> name of attempt spans: <c>Gloaming.Messaging</c>.</summary>
    public const string ActivitySourceName = "Gloaming.Messaging";

    /// <summary>The <see cref="Meter"/> name of attempt metrics: <c>Gloaming.Messaging</c>.</summary>
    public const string MeterName = "Gloaming.Messaging";

    private const string OperationName = "messaging.operation.name";

    // The informational version without the commit; the assembly version is 1.0.0.0 in every release.
    private static readonly string? Version = typeof(MessagingInstrumentation)
        .Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0];

    internal static readonly ActivitySource Activities = new(ActivitySourceName, Version);
    private static readonly Meter Measurements = new(MeterName, Version);
    internal static readonly Counter<long> Attempts = Measurements.CreateCounter<long>(
        "gloaming.messaging.attempts",
        "{attempt}",
        "Finished dispatch and processing attempts."
    );

    // The buckets that the OpenTelemetry semantic conventions advise for messaging durations.
    internal static readonly Histogram<double> Duration = Measurements.CreateHistogram(
        "gloaming.messaging.attempt.duration",
        "s",
        "Duration of a dispatch or processing attempt.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries =
            [
                0.005,
                0.01,
                0.025,
                0.05,
                0.075,
                0.1,
                0.25,
                0.5,
                0.75,
                1,
                2.5,
                5,
                7.5,
                10,
            ],
        }
    );

    internal static readonly Histogram<int> BatchSize = Measurements.CreateHistogram(
        "gloaming.messaging.batch.size",
        "{message}",
        "Messages claimed by one dispatch, or locked by one processing step, that asked for more than one.",
        advice: new InstrumentAdvice<int>
        {
            HistogramBucketBoundaries = [1, 2, 5, 10, 25, 50, 100, 250, 500, 1000],
        }
    );

    // A gloaming.messaging.outbox.dispatch_batch span of kind Internal under the current activity, the
    // parent of the spans of its messages. Records the size, whether or not the span is sampled.
    // Throws what a listener throws, after it has ended a span that had started.
    internal static Activity? StartDispatchBatch(int claimed) =>
        StartBatch("gloaming.messaging.outbox.dispatch_batch", "dispatch", claimed);

    // The same for the deliveries that a processing batch locked, as a
    // gloaming.messaging.inbox.process_batch span.
    internal static Activity? StartProcessBatch(int locked) =>
        StartBatch("gloaming.messaging.inbox.process_batch", "process", locked);

    private static Activity? StartBatch(string name, string operation, int size)
    {
        BatchSize.Record(size, new KeyValuePair<string, object?>(OperationName, operation));
        var activity = Activities.CreateActivity(name, ActivityKind.Internal);
        activity?.SetTag(OperationName, operation);
        activity?.SetTag("messaging.batch.message_count", size);
        var diagnostics = new DiagnosticSteps();
        diagnostics.Run(() => activity?.Start());
        if (diagnostics.Faults.Count > 0)
            diagnostics.Run(() => activity?.Dispose());

        diagnostics.ThrowFirstFault();

        return activity;
    }

    // The attempts below start without a throw: MessagingAttempt.StartFault holds a listener's.

    // A gloaming.messaging.outbox.dispatch span of kind Internal under the current activity, linked
    // to the message's stored trace context, recording metrics with operation dispatch.
    internal static MessagingAttempt StartDispatch(OutgoingMessage message) =>
        new(
            MessagingAttempt.Operation.Dispatch,
            message.MessageId,
            message.CorrelationId,
            message.CausationId,
            message.TraceParent,
            message.TraceState
        );

    // A dispatch attempt for a stored row that no longer forms a message: the message identity
    // only, with no correlation, causation or upstream link.
    internal static MessagingAttempt StartDispatch(Guid messageId) =>
        new(MessagingAttempt.Operation.Dispatch, messageId, null, null, null, null);

    // A gloaming.messaging.inbox.process span of kind Consumer under the current activity, linked
    // to the message's stored trace context, recording metrics with operation process.
    internal static MessagingAttempt StartProcess(IncomingMessage message) =>
        new(
            MessagingAttempt.Operation.Process,
            message.MessageId,
            message.CorrelationId,
            message.CausationId,
            message.TraceParent,
            message.TraceState
        );

    // A processing attempt for a stored row that no longer forms a message.
    internal static MessagingAttempt StartProcess(Guid messageId) =>
        new(MessagingAttempt.Operation.Process, messageId, null, null, null, null);
}
