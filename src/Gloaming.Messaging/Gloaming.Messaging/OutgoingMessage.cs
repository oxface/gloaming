using System.Diagnostics;
using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging;

/// <summary>A retained delivery identity and consumer-selected wire contract, independent of transport.</summary>
public sealed class OutgoingMessage
{
    /// <summary>Creates an immutable wire envelope and clones its JSON payload.</summary>
    /// <remarks>
    /// Business text is admitted by <see cref="TextAdmission"/>: text longer than 256 UTF-16 code
    /// units, or containing NUL or an unpaired surrogate, is rejected with
    /// <see cref="ArgumentException"/>. The route key also follows
    /// <see cref="MessagingStorageRules.AdmitKey"/>, which refuses a trailing space. Unusable trace
    /// context is omitted instead of rejected.
    /// </remarks>
    /// <param name="messageId">Delivery identity retained unchanged across publication retries.</param>
    /// <param name="routeKey">Logical routing key interpreted by the consumer's publisher.</param>
    /// <param name="messageName">Stable wire-contract alias, independent of CLR type names and routing.</param>
    /// <param name="schemaVersion">Positive version of the named wire contract.</param>
    /// <param name="payload">Already serialized, non-null JSON admitted by <see cref="JsonAdmission"/>: at most 64 nested containers, only values jsonb can store, no property name repeated within an object and no number whose positional form is more than 320 characters longer than written. Its size is checked by the store that writes it; serialization policy belongs to the consumer.</param>
    /// <param name="tenantKey">Optional opaque tenant metadata. This neither admits a tenant nor grants authority.</param>
    /// <param name="correlationId">Optional conversation identity; does not deduplicate delivery.</param>
    /// <param name="causationId">Optional identity of the immediate cause of this message.</param>
    /// <param name="traceParent">Optional explicitly supplied W3C upstream context, retained only in the 55-character lowercase W3C form; any other value is omitted, so invalid values do not reject business work.</param>
    /// <param name="traceState">Optional opaque W3C vendor state, retained only with a retained parent and when it is at most 512 printable ASCII or tab characters; otherwise omitted. Not an identity or admission credential.</param>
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

    /// <summary>Serializes a typed payload using explicit consumer options and returns a non-generic envelope.</summary>
    /// <remarks>Without <paramref name="traceParent"/>, the envelope takes its trace context from
    /// <see cref="Activity.Current"/>, when there is one. The constructor reads no activity, so use it
    /// for a message that must carry no trace context.</remarks>
    /// <typeparam name="TPayload">The producer's wire payload type; it does not propagate into storage or dispatch.</typeparam>
    /// <param name="messageId">Delivery identity retained unchanged across publication retries.</param>
    /// <param name="routeKey">Logical routing key interpreted by the consumer's publisher.</param>
    /// <param name="messageName">Stable wire-contract alias, independent of CLR type names.</param>
    /// <param name="schemaVersion">Positive version of the named wire contract.</param>
    /// <param name="payload">The non-null wire payload to serialize.</param>
    /// <param name="serializerOptions">Consumer-selected JSON policy, including converters and type metadata.</param>
    /// <param name="tenantKey">Optional opaque tenant metadata; grants no authority.</param>
    /// <param name="correlationId">Optional conversation identity.</param>
    /// <param name="causationId">Optional identity of the immediate cause.</param>
    /// <param name="traceParent">The W3C context of another producer activity than the current one, or
    /// null for the current one.</param>
    /// <param name="traceState">The opaque vendor state of <paramref name="traceParent"/>; ignored
    /// without it.</param>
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

    /// <summary>Identifies this delivery; all retries retain the same value.</summary>
    public Guid MessageId { get; }

    /// <summary>Consumer-defined logical routing key, not necessarily a physical queue or endpoint.</summary>
    public string RouteKey { get; }

    /// <summary>Stable wire-contract alias; together with SchemaVersion identifies the payload contract.</summary>
    public string MessageName { get; }

    /// <summary>Positive version of the named wire contract.</summary>
    public int SchemaVersion { get; }

    /// <summary>Owned JSON value, independent of the source JsonDocument's lifetime.</summary>
    public JsonElement Payload { get; }

    /// <summary>Optional opaque tenant metadata. Does not admit a tenant or grant access.</summary>
    public string? TenantKey { get; }

    /// <summary>Optional conversation identity, independent of delivery deduplication.</summary>
    public string? CorrelationId { get; }

    /// <summary>Optional identity of the immediate cause, usually the preceding MessageId.</summary>
    public string? CausationId { get; }

    /// <summary>W3C context of the producer activity; diagnostic only and independent of business identity.</summary>
    public string? TraceParent { get; }

    /// <summary>Opaque vendor state accompanying TraceParent; interpreted by native diagnostics.</summary>
    public string? TraceState { get; }
}
