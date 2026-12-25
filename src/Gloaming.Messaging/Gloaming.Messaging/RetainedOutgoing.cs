using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>The stored values of one claimed outbox row, as an
/// <see cref="OutboxDispatcher{TStore}"/> step reads them. The envelope columns are text, so a
/// retained row that current envelope admission rejects is still claimed and can be
/// dead-lettered under its claim.</summary>
/// <param name="MessageId">The retained delivery identity.</param>
/// <param name="RouteKey">The retained route key.</param>
/// <param name="MessageName">The retained wire-contract alias.</param>
/// <param name="SchemaVersion">The retained wire-contract version.</param>
/// <param name="Payload">The retained JSON payload as text, as the publisher should receive it.</param>
/// <param name="TenantKey">The retained tenant metadata, if any.</param>
/// <param name="CorrelationId">The retained correlation identity, if any.</param>
/// <param name="CausationId">The retained causation identity, if any.</param>
/// <param name="TraceParent">The retained W3C trace parent, if any.</param>
/// <param name="TraceState">The retained W3C trace state, if any.</param>
/// <param name="FailureCount">The stored failure count before this attempt.</param>
/// <param name="FailuresSinceRedrive">The stored failures since the latest operator redrive, before
/// this attempt.</param>
public sealed record RetainedOutgoing(
    Guid MessageId,
    string RouteKey,
    string MessageName,
    int SchemaVersion,
    string Payload,
    string? TenantKey,
    string? CorrelationId,
    string? CausationId,
    string? TraceParent,
    string? TraceState,
    long FailureCount,
    long FailuresSinceRedrive
)
{
    /// <summary>Names the message without its payload, tenant or trace context.</summary>
    /// <returns>The message ID, route key, message name, schema version and failure count.</returns>
    public override string ToString() =>
        $"{nameof(RetainedOutgoing)} {{ {nameof(MessageId)} = {MessageId}, {nameof(RouteKey)} = {RouteKey}, {nameof(MessageName)} = {MessageName}, {nameof(SchemaVersion)} = {SchemaVersion}, {nameof(FailureCount)} = {FailureCount} }}";

    // Parses the stored JSON text and runs the envelope's constructor. A JsonException or
    // ArgumentException means current admission rejects the retained values; both repeat on every
    // attempt.
    internal OutgoingMessage Rebuild()
    {
        using var document = JsonDocument.Parse(Payload);
        return new(
            MessageId,
            RouteKey,
            MessageName,
            SchemaVersion,
            document.RootElement,
            TenantKey,
            CorrelationId,
            CausationId,
            TraceParent,
            TraceState
        );
    }
}
