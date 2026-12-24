using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;

namespace Gloaming.Messaging.Kafka;

/// <summary>Maps message envelopes to Kafka records and back, with fixed header names.</summary>
/// <remarks>
/// The functions only convert values. Topic, partition, delivery reports, offsets and which
/// messages a topic accepts belong to the caller.
/// </remarks>
public static class KafkaEnvelope
{
    private const string MessageId = "message-id";
    private const string MessageName = "message-name";
    private const string Producer = "producer-module";
    private const string SchemaVersion = "schema-version";
    private const string TenantKey = "tenant-key";
    private const string CorrelationId = "correlation-id";
    private const string CausationId = "causation-id";
    private const string TraceParent = "traceparent";
    private const string TraceState = "tracestate";

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>Creates the record that carries a message.</summary>
    /// <remarks>
    /// The value is the UTF-8 text of <see cref="OutgoingMessage.Payload"/>, and every header is
    /// UTF-8 text. An absent optional value writes no header. The route key is not written, because
    /// routing belongs to the caller.
    /// </remarks>
    /// <param name="message">The message to publish.</param>
    /// <param name="producerKey">
    /// The sending module's stable key, which the receiver passes to <see cref="Read"/>.
    /// </param>
    /// <param name="recordKey">
    /// The record's key, or <see langword="null"/> for a record without a key. The record holds this
    /// array and not a copy, so don't change it before the record is produced. The key
    /// decides the partition and nothing else: <see cref="Read"/> ignores it, and it gives no order,
    /// because the outbox promises none.
    /// </param>
    /// <param name="activity">
    /// The activity that publishes, usually <see cref="Activity.Current"/>. Its context replaces the
    /// message's retained trace context as a whole; <see langword="null"/> writes the retained one.
    /// </param>
    /// <returns>A new record, which the caller may change before producing it.</returns>
    /// <exception cref="ArgumentException">
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses <paramref name="producerKey"/>.
    /// </exception>
    public static Message<byte[], byte[]> ToMessage(
        OutgoingMessage message,
        string producerKey,
        byte[]? recordKey,
        Activity? activity
    )
    {
        ArgumentNullException.ThrowIfNull(message);
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));

        var headers = new Headers();
        Add(MessageId, message.MessageId.ToString());
        Add(MessageName, message.MessageName);
        Add(Producer, producerKey);
        Add(SchemaVersion, message.SchemaVersion.ToString(CultureInfo.InvariantCulture));
        Add(TenantKey, message.TenantKey);
        Add(CorrelationId, message.CorrelationId);
        Add(CausationId, message.CausationId);
        // One coherent parent and state pair: never the activity's parent with the retained state.
        Add(TraceParent, activity is null ? message.TraceParent : activity.Id);
        Add(TraceState, activity is null ? message.TraceState : activity.TraceStateString);

        return new Message<byte[], byte[]>
        {
            Key = recordKey!,
            Value = Encoding.UTF8.GetBytes(message.Payload.GetRawText()),
            Headers = headers,
        };

        void Add(string name, string? value)
        {
            if (value is not null)
                headers.Add(name, Encoding.UTF8.GetBytes(value));
        }
    }

    /// <summary>Reads a record's envelope and copies its payload.</summary>
    /// <remarks>
    /// Kafka allows a header name to repeat. A repeated identity or business header is refused,
    /// because either value could be the wrong one. A null header value counts as absent; an empty
    /// one does not. Headers of other names are ignored. The last trace context is read, because
    /// client instrumentation appends its own: when <c>traceparent</c> repeats, a <c>tracestate</c>
    /// before the last one belongs to another trace and is dropped. Trace context that is not in W3C
    /// form is omitted instead of rejected. The result states what the record says; whether this
    /// receiver accepts the message name, version and tenant is the caller's decision.
    /// </remarks>
    /// <param name="record">The consumed record, whose key is not read.</param>
    /// <param name="producerKey">
    /// The key of the only producer the caller trusts on this topic. A record whose producer header
    /// is not exactly this text is refused.
    /// </param>
    /// <returns>The envelope, under <paramref name="producerKey"/>.</returns>
    /// <exception cref="MessageEnvelopeException">
    /// The record is not a valid envelope; <see cref="MessageEnvelopeException.Reason"/> says which
    /// part.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses <paramref name="producerKey"/>.
    /// </exception>
    public static IncomingMessage Read(Message<byte[], byte[]> record, string producerKey)
    {
        ArgumentNullException.ThrowIfNull(record);
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));

        var headers = record.Headers ?? [];
        if (
            !Guid.TryParse(
                Text(headers, MessageId, MessageEnvelopeFailure.InvalidMessageId),
                out Guid messageId
            )
            || messageId == Guid.Empty
        )
            throw new MessageEnvelopeException(MessageEnvelopeFailure.InvalidMessageId);

        if (Text(headers, Producer, MessageEnvelopeFailure.UnexpectedProducer) != producerKey)
            throw new MessageEnvelopeException(MessageEnvelopeFailure.UnexpectedProducer);

        // TryParse alone would ignore trailing NUL characters.
        string? version = Text(headers, SchemaVersion, MessageEnvelopeFailure.InvalidSchemaVersion);
        if (
            version.AsSpan().ContainsAnyExceptInRange('0', '9')
            || !int.TryParse(
                version,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int schemaVersion
            )
            || schemaVersion == 0
        )
            throw new MessageEnvelopeException(MessageEnvelopeFailure.InvalidSchemaVersion);

        var (traceParent, traceState) = TraceContext(headers);
        try
        {
            // Kafka's deletion marker has no value, which parses as empty text and so is refused.
            using var document = JsonDocument.Parse(record.Value);
            if (document.RootElement.ValueKind == JsonValueKind.Null)
                throw new JsonException("A message requires a non-null JSON payload.");

            return new(
                messageId,
                producerKey,
                Text(headers, MessageName)!,
                schemaVersion,
                document.RootElement,
                Text(headers, TenantKey),
                Text(headers, CorrelationId),
                Text(headers, CausationId),
                traceParent,
                traceState
            );
        }
        catch (JsonException failure)
        {
            throw new MessageEnvelopeException(MessageEnvelopeFailure.InvalidPayload, failure);
        }
        catch (ArgumentException failure)
        {
            throw new MessageEnvelopeException(MessageEnvelopeFailure.InvalidText, failure);
        }
    }

    // A null header value counts as absent. Replacing invalid bytes could turn one tenant key
    // into another, so they are refused.
    private static string? Text(
        Headers headers,
        string name,
        MessageEnvelopeFailure reason = MessageEnvelopeFailure.InvalidText
    )
    {
        IHeader? found = null;
        foreach (var header in headers)
        {
            if (header.Key != name)
                continue;
            if (found is not null)
                throw new MessageEnvelopeException(reason);

            found = header;
        }

        try
        {
            return found?.GetValueBytes() is { } bytes ? StrictUtf8.GetString(bytes) : null;
        }
        catch (DecoderFallbackException failure)
        {
            throw new MessageEnvelopeException(reason, failure);
        }
    }

    // The parent and state that were written last. A repeated parent starts another context, so it
    // drops the state before it. Diagnostic metadata must not reject an otherwise valid record.
    private static (string? Parent, string? State) TraceContext(Headers headers)
    {
        bool found = false;
        string? parent = null;
        string? state = null;
        foreach (var header in headers)
            if (header.Key == TraceParent)
            {
                if (found)
                    state = null;

                found = true;
                parent = DiagnosticText(header);
            }
            else if (header.Key == TraceState)
                state = DiagnosticText(header);

        return (parent, state);
    }

    private static string? DiagnosticText(IHeader header) =>
        header.GetValueBytes() is { } bytes ? Encoding.UTF8.GetString(bytes) : null;
}
