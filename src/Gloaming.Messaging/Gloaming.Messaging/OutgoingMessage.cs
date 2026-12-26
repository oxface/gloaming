using System.Diagnostics;
using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging;

/// <summary>A message to send, with its delivery identity, wire contract and payload, independent
/// of transport.</summary>
public sealed class OutgoingMessage
{
    /// <summary>Checks a message to send and clones its JSON payload.</summary>
    /// <remarks>
    /// The text values pass <see cref="TextAdmission"/>: at most 256 UTF-16 code units, no NUL and
    /// no unpaired surrogate. The route key also passes
    /// <see cref="MessagingStorageRules.AdmitKey"/>, which refuses a trailing space. The payload
    /// passes <see cref="JsonAdmission.Admit(JsonElement, string)"/>; the store that writes it
    /// checks its size. A <paramref name="traceParent"/> that is not in the 55-character lowercase
    /// W3C form is omitted, and so is a <paramref name="traceState"/> without a kept parent or with
    /// more than 512 characters or characters other than printable ASCII and tab: trace context
    /// never rejects business work.
    /// </remarks>
    /// <param name="messageId">The ID of the delivery, the same on every publication retry.</param>
    /// <param name="routeKey">The routing key that the consumer's publisher interprets.</param>
    /// <param name="messageName">The stable name of the payload's contract, independent of CLR type
    /// names and routing.</param>
    /// <param name="schemaVersion">The positive version of that contract.</param>
    /// <param name="payload">The serialized, non-null JSON payload.</param>
    /// <param name="tenantKey">The tenant, or null; it grants no authority.</param>
    /// <param name="correlationId">The conversation's ID, or null; it does not deduplicate
    /// delivery.</param>
    /// <param name="causationId">The ID of the immediate cause, or null.</param>
    /// <param name="traceParent">The producer's W3C trace parent, or null.</param>
    /// <param name="traceState">The W3C trace state of that parent, or null.</param>
    /// <exception cref="ArgumentException">The message ID is empty, the version is not positive, a
    /// key or text value is blank or refused, or the payload is null.</exception>
    /// <exception cref="JsonException">The payload breaks an admission rule.</exception>
    public OutgoingMessage(
        Guid messageId,
        string routeKey,
        string messageName,
        int schemaVersion,
        JsonElement payload,
        string? tenantKey = null,
        string? correlationId = null,
        string? causationId = null,
        string? traceParent = null,
        string? traceState = null
    )
    {
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        MessagingStorageRules.AdmitKey(routeKey, nameof(routeKey));
        ArgumentException.ThrowIfNullOrWhiteSpace(messageName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaVersion);
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw new ArgumentException(
                "A message requires a non-null JSON payload.",
                nameof(payload)
            );
        if (tenantKey is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(tenantKey);
        if (correlationId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(correlationId);
        if (causationId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(causationId);
        TextAdmission.Admit(messageName, nameof(messageName));
        TextAdmission.Admit(tenantKey, nameof(tenantKey));
        TextAdmission.Admit(correlationId, nameof(correlationId));
        TextAdmission.Admit(causationId, nameof(causationId));

        MessageId = messageId;
        RouteKey = routeKey;
        MessageName = messageName;
        SchemaVersion = schemaVersion;
        // Own the payload independently of the caller's JsonDocument lifetime.
        Payload = JsonAdmission.Admit(payload, "message payload");
        TenantKey = tenantKey;
        CorrelationId = correlationId;
        CausationId = causationId;
        (TraceParent, TraceState) = EnvelopeText.TraceContext(traceParent, traceState);
    }

    /// <summary>Serializes a typed payload with the consumer's options and creates the
    /// message.</summary>
    /// <remarks>Without <paramref name="traceParent"/>, the message takes its trace context from
    /// <see cref="Activity.Current"/>, when there is one. The constructor reads no activity, so use
    /// it for a message that must carry no trace context.</remarks>
    /// <typeparam name="TPayload">The payload type, which storage and dispatch do not
    /// know.</typeparam>
    /// <param name="messageId">The ID of the delivery, the same on every publication retry.</param>
    /// <param name="routeKey">The routing key that the consumer's publisher interprets.</param>
    /// <param name="messageName">The stable name of the payload's contract, independent of CLR type
    /// names.</param>
    /// <param name="schemaVersion">The positive version of that contract.</param>
    /// <param name="payload">The non-null payload to serialize.</param>
    /// <param name="serializerOptions">The options, including converters and type metadata.</param>
    /// <param name="tenantKey">The tenant, or null; it grants no authority.</param>
    /// <param name="correlationId">The conversation's ID, or null.</param>
    /// <param name="causationId">The ID of the immediate cause, or null.</param>
    /// <param name="traceParent">The W3C context of another producer activity than the current one, or
    /// null for the current one.</param>
    /// <param name="traceState">The trace state of <paramref name="traceParent"/>; ignored without
    /// it.</param>
    /// <returns>The message.</returns>
    /// <exception cref="ArgumentException">The message ID is empty, the version is not positive, a
    /// key or text value is blank or refused, or the payload is null.</exception>
    /// <exception cref="JsonException">The payload breaks an admission rule.</exception>
    public static OutgoingMessage FromPayload<TPayload>(
        Guid messageId,
        string routeKey,
        string messageName,
        int schemaVersion,
        TPayload payload,
        JsonSerializerOptions serializerOptions,
        string? tenantKey = null,
        string? correlationId = null,
        string? causationId = null,
        string? traceParent = null,
        string? traceState = null
    )
    {
        ArgumentNullException.ThrowIfNull(serializerOptions);

        if (traceParent is null)
            (traceParent, traceState) = (Activity.Current?.Id, Activity.Current?.TraceStateString);

        return new(
            messageId,
            routeKey,
            messageName,
            schemaVersion,
            JsonSerializer.SerializeToElement(payload, serializerOptions),
            tenantKey,
            correlationId,
            causationId,
            traceParent,
            traceState
        );
    }

    /// <summary>Identifies this delivery; all retries keep the same value.</summary>
    public Guid MessageId { get; }

    /// <summary>Consumer-defined logical routing key, not necessarily a physical queue or endpoint.</summary>
    public string RouteKey { get; }

    /// <summary>Stable wire-contract alias; together with SchemaVersion identifies the payload contract.</summary>
    public string MessageName { get; }

    /// <summary>Positive version of the named wire contract.</summary>
    public int SchemaVersion { get; }

    /// <summary>Owned JSON value, independent of the source JsonDocument's lifetime.</summary>
    public JsonElement Payload { get; }

    /// <summary>Optional opaque tenant metadata, which neither admits a tenant nor grants
    /// access.</summary>
    public string? TenantKey { get; }

    /// <summary>Optional conversation identity, independent of delivery deduplication.</summary>
    public string? CorrelationId { get; }

    /// <summary>Optional identity of the immediate cause, usually the preceding MessageId.</summary>
    public string? CausationId { get; }

    /// <summary>W3C context of the producer activity; diagnostic only and independent of business identity.</summary>
    public string? TraceParent { get; }

    /// <summary>Vendor state that accompanies <see cref="TraceParent"/>, for the tracing system to
    /// interpret.</summary>
    public string? TraceState { get; }
}
