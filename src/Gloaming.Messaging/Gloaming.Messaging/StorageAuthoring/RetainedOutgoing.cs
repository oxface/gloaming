using System.Text.Json;

namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>The stored values of one claimed outbox row, as an
/// <see cref="OutboxDispatcher{TStore}"/> step reads them.</summary>
/// <remarks>The envelope columns are text, so a stored row that current envelope admission rejects
/// is still claimed and can be dead-lettered under its claim.</remarks>
/// <param name="MessageId">The stored message identity.</param>
/// <param name="RouteKey">The stored route key.</param>
/// <param name="MessageName">The stored wire-contract alias.</param>
/// <param name="SchemaVersion">The stored wire-contract version.</param>
/// <param name="Payload">The stored JSON payload as text, as the publisher should receive
/// it.</param>
/// <param name="TenantKey">The stored tenant metadata, if any.</param>
/// <param name="CorrelationId">The stored correlation identity, if any.</param>
/// <param name="CausationId">The stored causation identity, if any.</param>
/// <param name="TraceParent">The stored W3C trace parent, if any.</param>
/// <param name="TraceState">The stored W3C trace state, if any.</param>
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
    // ArgumentException means current admission rejects the stored values; both repeat on every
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
