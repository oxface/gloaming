using System.Diagnostics;
using System.Text;
using System.Text.Json;
using global::RabbitMQ.Client;

namespace Gloaming.Messaging.RabbitMQ;

/// <summary>Maps message envelopes to AMQP properties and back, with fixed header names.</summary>
/// <remarks>
/// The functions only convert values. Exchange, routing key, confirms, acknowledgement and which
/// messages a queue accepts belong to the caller.
/// </remarks>
public static class RabbitMqEnvelope
{
    private const string Producer = "producer-module";
    private const string SchemaVersion = "schema-version";
    private const string TenantKey = "tenant-key";
    private const string CausationId = "causation-id";
    private const string TraceParent = "traceparent";
    private const string TraceState = "tracestate";

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>Creates the properties that carry a message's metadata.</summary>
    /// <remarks>
    /// The properties are persistent and declare a JSON body; publish the UTF-8 text of
    /// <see cref="OutgoingMessage.Payload"/> with them. An absent optional value writes no header.
    /// The route key is not written, because routing belongs to the caller.
    /// </remarks>
    /// <param name="message">The message to publish.</param>
    /// <param name="producerKey">
    /// The sending module's stable key, which the receiver passes to <see cref="Read"/>.
    /// </param>
    /// <param name="activity">
    /// The activity that publishes, usually <see cref="Activity.Current"/>. Its context replaces the
    /// message's retained trace context as a whole; <see langword="null"/> writes the retained one.
    /// </param>
    /// <returns>New properties, which the caller may change before publishing.</returns>
    /// <exception cref="ArgumentException">
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses <paramref name="producerKey"/>.
    /// </exception>
    public static BasicProperties ToProperties(
        OutgoingMessage message,
        string producerKey,
        Activity? activity
    )
    {
        ArgumentNullException.ThrowIfNull(message);
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));

        var headers = new Dictionary<string, object?>
        {
            [Producer] = producerKey,
            [SchemaVersion] = message.SchemaVersion,
        };
        Add(TenantKey, message.TenantKey);
        Add(CausationId, message.CausationId);
        // One coherent parent and state pair: never the activity's parent with the retained state.
        Add(TraceParent, activity is null ? message.TraceParent : activity.Id);
        Add(TraceState, activity is null ? message.TraceState : activity.TraceStateString);

        return new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            MessageId = message.MessageId.ToString(),
            Type = message.MessageName,
            CorrelationId = message.CorrelationId,
            Headers = headers,
        };

        void Add(string name, string? value)
        {
            if (value is not null)
                headers.Add(name, value);
        }
    }

    /// <summary>Reads a delivery's envelope and copies its payload.</summary>
    /// <remarks>
    /// A null header counts as absent; an empty one does not. Trace context that is not text or not
    /// in W3C form is omitted instead of rejected. The result states what the delivery says; whether
    /// this receiver accepts the message name, version and tenant is the caller's decision.
    /// </remarks>
    /// <param name="properties">The delivery's native properties.</param>
    /// <param name="body">The delivery's body, which is not used after the call.</param>
    /// <param name="producerKey">
    /// The key of the only producer the caller trusts on this queue. A delivery whose producer
    /// header is not exactly this text is refused.
    /// </param>
    /// <returns>The envelope, under <paramref name="producerKey"/>.</returns>
    /// <exception cref="MessageEnvelopeException">
    /// The delivery is not a valid envelope; <see cref="MessageEnvelopeException.Reason"/> says
    /// which part.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses <paramref name="producerKey"/>.
    /// </exception>
    public static IncomingMessage Read(
        IReadOnlyBasicProperties properties,
        ReadOnlyMemory<byte> body,
        string producerKey
    )
    {
        ArgumentNullException.ThrowIfNull(properties);
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));

        if (!Guid.TryParse(properties.MessageId, out Guid messageId) || messageId == Guid.Empty)
            throw new MessageEnvelopeException(MessageEnvelopeFailure.InvalidMessageId);

        if (Text(properties, Producer, MessageEnvelopeFailure.UnexpectedProducer) != producerKey)
            throw new MessageEnvelopeException(MessageEnvelopeFailure.UnexpectedProducer);

        if (Header(properties, SchemaVersion) is not int schemaVersion || schemaVersion <= 0)
            throw new MessageEnvelopeException(MessageEnvelopeFailure.InvalidSchemaVersion);

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Null)
                throw new JsonException("A message requires a non-null JSON payload.");

            return new(
                messageId,
                producerKey,
                properties.Type!,
                schemaVersion,
                document.RootElement,
                Text(properties, TenantKey),
                properties.CorrelationId,
                Text(properties, CausationId),
                DiagnosticText(properties, TraceParent),
                DiagnosticText(properties, TraceState)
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

    // The broker returns a text header as UTF-8 bytes. Replacing invalid bytes could turn one
    // tenant key into another, so they are refused.
    private static string? Text(
        IReadOnlyBasicProperties properties,
        string name,
        MessageEnvelopeFailure reason = MessageEnvelopeFailure.InvalidText
    )
    {
        try
        {
            return Header(properties, name) switch
            {
                null => null,
                byte[] bytes => StrictUtf8.GetString(bytes),
                string text => text,
                _ => throw new MessageEnvelopeException(reason),
            };
        }
        catch (DecoderFallbackException failure)
        {
            throw new MessageEnvelopeException(reason, failure);
        }
    }

    // Diagnostic metadata must not reject an otherwise valid delivery.
    private static string? DiagnosticText(IReadOnlyBasicProperties properties, string name) =>
        Header(properties, name) switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            string text => text,
            _ => null,
        };

    private static object? Header(IReadOnlyBasicProperties properties, string name) =>
        properties.Headers is { } headers && headers.TryGetValue(name, out object? value)
            ? value
            : null;
}
