using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Gloaming.Messaging;

/// <summary>
/// Native trace and metric instrumentation for transports and providers that dispatch outgoing
/// messages or process incoming ones.
/// </summary>
/// <remarks>
/// Hosts subscribe with <see cref="ActivitySourceName"/> and <see cref="MeterName"/>, for example
/// through OpenTelemetry's <c>AddSource</c> and <c>AddMeter</c>; Gloaming adds no exporter, SDK or
/// logging. A provider wraps each dispatch or processing attempt in a <see cref="MessagingAttempt"/>
/// started here, so every provider emits the same span names, attributes and metrics.
/// </remarks>
public static class MessagingInstrumentation
{
    /// <summary>The <see cref="ActivitySource"/> name of attempt spans: <c>Gloaming.Messaging</c>.</summary>
    public const string ActivitySourceName = "Gloaming.Messaging";

    /// <summary>The <see cref="Meter"/> name of attempt metrics: <c>Gloaming.Messaging</c>.</summary>
    public const string MeterName = "Gloaming.Messaging";

    internal static readonly ActivitySource Activities = new(ActivitySourceName);
    private static readonly Meter Measurements = new(MeterName);
    internal static readonly Counter<long> Attempts = Measurements.CreateCounter<long>(
        "gloaming.messaging.attempts",
        "{attempt}"
    );
    internal static readonly Histogram<double> Duration = Measurements.CreateHistogram<double>(
        "gloaming.messaging.attempt.duration",
        "s"
    );

    /// <summary>Starts an attempt to publish a retained outgoing message.</summary>
    /// <remarks>
    /// The attempt is a <c>gloaming.outbox.dispatch</c> span of kind
    /// <see cref="ActivityKind.Internal"/> under the current activity, linked to the message's
    /// retained trace context, and records metrics with <c>operation</c> <c>dispatch</c>.
    /// </remarks>
    /// <param name="message">The rebuilt message the provider is about to publish.</param>
    /// <returns>The started attempt; complete, cancel or fail it, then dispose it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    public static MessagingAttempt StartDispatch(OutgoingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new(
            MessagingAttempt.Operation.Dispatch,
            message.MessageId,
            message.CorrelationId,
            message.CausationId,
            message.TraceParent,
            message.TraceState
        );
    }

    /// <summary>Starts a dispatch attempt for a retained row that no longer forms a message.</summary>
    /// <remarks>
    /// Use this when the stored envelope can't be rebuilt, so the attempt carries the message
    /// identity only: no correlation, causation or upstream link.
    /// </remarks>
    /// <param name="messageId">The retained delivery identity.</param>
    /// <returns>The started attempt; complete, cancel or fail it, then dispose it.</returns>
    public static MessagingAttempt StartDispatch(Guid messageId) =>
        new(MessagingAttempt.Operation.Dispatch, messageId, null, null, null, null);

    /// <summary>Starts an attempt to process a retained incoming message.</summary>
    /// <remarks>
    /// The attempt is a <c>gloaming.inbox.process</c> span of kind
    /// <see cref="ActivityKind.Consumer"/> under the current activity, linked to the message's
    /// retained trace context, and records metrics with <c>operation</c> <c>process</c>.
    /// </remarks>
    /// <param name="message">The rebuilt message the provider is about to hand to its handler.</param>
    /// <returns>The started attempt; complete, cancel or fail it, then dispose it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    public static MessagingAttempt StartProcess(IncomingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new(
            MessagingAttempt.Operation.Process,
            message.MessageId,
            message.CorrelationId,
            message.CausationId,
            message.TraceParent,
            message.TraceState
        );
    }

    /// <summary>Starts a processing attempt for a retained row that no longer forms a message.</summary>
    /// <remarks>
    /// Use this when the stored envelope can't be rebuilt, so the attempt carries the message
    /// identity only: no correlation, causation or upstream link.
    /// </remarks>
    /// <param name="messageId">The retained delivery identity.</param>
    /// <returns>The started attempt; complete, cancel or fail it, then dispose it.</returns>
    public static MessagingAttempt StartProcess(Guid messageId) =>
        new(MessagingAttempt.Operation.Process, messageId, null, null, null, null);
}
