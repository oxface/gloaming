using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace Gloaming.Messaging;

/// <summary>
/// The names of the native trace and metric instrumentation that the outbox dispatchers and inbox
/// processors emit for each dispatch or processing attempt.
/// </summary>
/// <remarks>
/// Hosts subscribe with <see cref="ActivitySourceName"/> and <see cref="MeterName"/>, for example
/// through OpenTelemetry's <c>AddSource</c> and <c>AddMeter</c>; Gloaming adds no exporter or SDK.
/// <see cref="OutboxDispatcher{TStore}"/> and <see cref="InboxProcessor{TStore}"/> instrument each
/// attempt, so every database package emits the same span names, attributes and metrics. The source
/// and the meter carry the package version.
/// </remarks>
public static class MessagingInstrumentation
{
    /// <summary>The <see cref="ActivitySource"/> name of attempt spans: <c>Gloaming.Messaging</c>.</summary>
    public const string ActivitySourceName = "Gloaming.Messaging";

    /// <summary>The <see cref="Meter"/> name of attempt metrics: <c>Gloaming.Messaging</c>.</summary>
    public const string MeterName = "Gloaming.Messaging";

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

    // A gloaming.messaging.outbox.dispatch span of kind Internal under the current activity, linked
    // to the message's retained trace context, recording metrics with operation dispatch.
    internal static MessagingAttempt StartDispatch(OutgoingMessage message) =>
        new(
            MessagingAttempt.Operation.Dispatch,
            message.MessageId,
            message.CorrelationId,
            message.CausationId,
            message.TraceParent,
            message.TraceState
        );

    // A dispatch attempt for a retained row that no longer forms a message: the message identity
    // only, with no correlation, causation or upstream link.
    internal static MessagingAttempt StartDispatch(Guid messageId) =>
        new(MessagingAttempt.Operation.Dispatch, messageId, null, null, null, null);

    // A gloaming.messaging.inbox.process span of kind Consumer under the current activity, linked to
    // the message's retained trace context, recording metrics with operation process.
    internal static MessagingAttempt StartProcess(IncomingMessage message) =>
        new(
            MessagingAttempt.Operation.Process,
            message.MessageId,
            message.CorrelationId,
            message.CausationId,
            message.TraceParent,
            message.TraceState
        );

    // A processing attempt for a retained row that no longer forms a message.
    internal static MessagingAttempt StartProcess(Guid messageId) =>
        new(MessagingAttempt.Operation.Process, messageId, null, null, null, null);
}
