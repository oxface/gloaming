using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging;

/// <summary>An owned incoming wire envelope; transport trust and tenant admission belong to the receiver.</summary>
public sealed class IncomingMessage
{
    /// <summary>Checks a received message and clones its payload, independent of the transport's
    /// buffer or document.</summary>
    /// <remarks>
    /// The text values pass <see cref="TextAdmission"/>: at most 256 UTF-16 code units, no NUL and
    /// no unpaired surrogate. The producer key also passes
    /// <see cref="MessagingStorageRules.AdmitKey"/>, which refuses a trailing space. The payload
    /// passes <see cref="JsonAdmission.Admit(JsonElement, string)"/>; the store that writes it
    /// checks its size. A <paramref name="traceParent"/> that is not in the 55-character lowercase
    /// W3C form is omitted, and so is a <paramref name="traceState"/> without a kept parent or with
    /// more than 512 characters or characters other than printable ASCII and tab: trace context
    /// never rejects business work.
    /// </remarks>
    /// <param name="messageId">The ID of the delivery, the same on every retry.</param>
    /// <param name="producerKey">The producer's key, assigned by the receiving adapter that trusts
    /// the transport.</param>
    /// <param name="messageName">The stable name of the payload's contract.</param>
    /// <param name="schemaVersion">The positive version of that contract.</param>
    /// <param name="payload">The non-null JSON payload.</param>
    /// <param name="tenantKey">The tenant, or null; it grants no authority.</param>
    /// <param name="correlationId">The conversation's ID, or null; it does not identify a
    /// delivery.</param>
    /// <param name="causationId">The ID of the immediate cause, or null.</param>
    /// <param name="traceParent">The sender's W3C trace parent, or null.</param>
    /// <param name="traceState">The W3C trace state of that parent, or null.</param>
    /// <exception cref="ArgumentException">The message ID is empty, the version is not positive, a
    /// key or text value is blank or refused, or the payload is null.</exception>
    /// <exception cref="JsonException">The payload breaks an admission rule.</exception>
    public IncomingMessage(
        Guid messageId,
        string producerKey,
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
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));
        ArgumentException.ThrowIfNullOrWhiteSpace(messageName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaVersion);
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            throw new ArgumentException(
                "An incoming message requires non-null JSON.",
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
        ProducerKey = producerKey;
        MessageName = messageName;
        SchemaVersion = schemaVersion;
        Payload = JsonAdmission.Admit(payload, "message payload");
        TenantKey = tenantKey;
        CorrelationId = correlationId;
        CausationId = causationId;
        (TraceParent, TraceState) = EnvelopeText.TraceContext(traceParent, traceState);
    }

    /// <summary>Delivery identity within its producer namespace.</summary>
    public Guid MessageId { get; }

    /// <summary>Receiver-assigned producer namespace; does not authenticate the sender by itself.</summary>
    public string ProducerKey { get; }

    /// <summary>Stable payload contract alias.</summary>
    public string MessageName { get; }

    /// <summary>Positive version of the named payload.</summary>
    public int SchemaVersion { get; }

    /// <summary>Owned wire JSON; deserialization and compatibility belong to the handler.</summary>
    public JsonElement Payload { get; }

    /// <summary>Optional opaque tenant metadata; does not admit a tenant.</summary>
    public string? TenantKey { get; }

    /// <summary>Optional conversation identity, independent of delivery deduplication.</summary>
    public string? CorrelationId { get; }

    /// <summary>Optional immediate cause identity.</summary>
    public string? CausationId { get; }

    /// <summary>Explicitly supplied W3C upstream context; diagnostic only and independent of business identity.</summary>
    public string? TraceParent { get; }

    /// <summary>Vendor state that accompanies <see cref="TraceParent"/>, for the tracing system to
    /// interpret.</summary>
    public string? TraceState { get; }
}
