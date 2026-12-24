using System.Text.Json;

namespace Gloaming.Messaging;

/// <summary>The stored values of one inbox delivery, as intake compares them with a redelivery and
/// an <see cref="InboxProcessor{TStore}"/> step reads them. The envelope columns are text, so a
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
    /// <summary>Names the delivery without its payload, tenant or trace context.</summary>
    /// <returns>The producer key, message ID and name, schema version and failure count.</returns>
    public override string ToString() =>
        $"{nameof(RetainedIncoming)} {{ {nameof(ProducerKey)} = {ProducerKey}, {nameof(MessageId)} = {MessageId}, {nameof(MessageName)} = {MessageName}, {nameof(SchemaVersion)} = {SchemaVersion}, {nameof(FailureCount)} = {FailureCount} }}";

    /// <summary>The arrival time stored with the delivery, or null when the store doesn't read
    /// it.</summary>
    /// <remarks>With <see cref="ReceiptId"/>, the address of the locked row for a database whose
    /// step writes its result through the row it holds, not through the delivery's identity.
    /// SQL Server's does, so that a step never waits for a lock on the primary key.</remarks>
    public DateTimeOffset? ReceivedAt { get; init; }

    /// <summary>The receipt generation stored with the delivery, or null when the store doesn't read
    /// it.</summary>
    /// <remarks>See <see cref="ReceivedAt"/>.</remarks>
    public Guid? ReceiptId { get; init; }

    /// <summary>Whether a redelivery of this delivery's identity carries the same business content,
    /// which makes it <see cref="InboxReceiveResult.AlreadyReceived"/> rather than a conflict.</summary>
    /// <param name="message">The redelivery, which the store matched to this row by subscription,
    /// producer and message identity.</param>
    /// <returns>True when the message name, schema version, tenant, correlation and causation are
    /// equal ordinally and the payloads are equal JSON values.</returns>
    /// <remarks>
    /// JSON values compare with <see cref="JsonElement.DeepEquals"/>: property order, insignificant
    /// whitespace, string escapes and number spelling (<c>1.0</c> and <c>1</c>) don't make a
    /// different payload; array order does. A retry may carry a different transport span, so trace
    /// context is not compared. A retained payload that no longer parses differs. PostgreSQL's
    /// <c>jsonb</c> equality is the same rule, which its store evaluates in SQL.
    /// </remarks>
    public bool HasSameContent(IncomingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        return MessageName == message.MessageName
            && SchemaVersion == message.SchemaVersion
            && TenantKey == message.TenantKey
            && CorrelationId == message.CorrelationId
            && CausationId == message.CausationId
            && SamePayload(message.Payload);
    }

    private bool SamePayload(JsonElement payload)
    {
        try
        {
            using var document = JsonDocument.Parse(Payload);
            return JsonElement.DeepEquals(document.RootElement, payload);
        }
        catch (JsonException)
        {
            return false;
        }
    }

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
