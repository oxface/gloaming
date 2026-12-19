using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>The stored values of one locked inbox delivery, as an
/// <see cref="InboxProcessor{TStore}"/> step reads them. The envelope columns are text, so a
/// retained row that current envelope admission rejects is still locked and can be dead-lettered
/// under that lock instead of being selected first again after every rollback.</summary>
/// <param name="ProducerKey">The retained producer namespace.</param>
/// <param name="MessageId">The retained delivery identity.</param>
/// <param name="FailureCount">The stored failure count before this attempt.</param>
/// <param name="FailuresSinceRedrive">The stored failures since the latest operator retry, before
/// this attempt.</param>
/// <param name="MessageName">The retained wire-contract alias.</param>
/// <param name="SchemaVersion">The retained wire-contract version.</param>
/// <param name="Payload">The retained JSON payload as text, as the handler should receive it.</param>
/// <param name="TenantKey">The retained tenant metadata, if any.</param>
/// <param name="CorrelationId">The retained correlation identity, if any.</param>
/// <param name="CausationId">The retained causation identity, if any.</param>
/// <param name="TraceParent">The retained W3C trace parent, if any.</param>
/// <param name="TraceState">The retained W3C trace state, if any.</param>
public sealed record RetainedIncoming(
    string ProducerKey,
    Guid MessageId,
    long FailureCount,
    long FailuresSinceRedrive,
    string MessageName,
    int SchemaVersion,
    string Payload,
    string? TenantKey,
    string? CorrelationId,
    string? CausationId,
    string? TraceParent,
    string? TraceState
)
{
    // Parses the stored JSON text and runs the envelope's constructor. A JsonException or
    // ArgumentException means current admission rejects the retained values; both repeat on every
    // attempt.
    internal IncomingMessage Rebuild()
    {
        using var document = JsonDocument.Parse(Payload);
        return new(
            MessageId,
            ProducerKey,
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
