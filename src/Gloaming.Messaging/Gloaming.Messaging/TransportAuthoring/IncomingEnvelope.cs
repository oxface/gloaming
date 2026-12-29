using System.Text;
using System.Text.Json;

namespace Gloaming.Messaging.TransportAuthoring;

/// <summary>Reads a delivery into an incoming message, for a transport's envelope mapping.</summary>
/// <remarks>A mapping that reads through it refuses a body or a text value with the same reason on
/// every transport.</remarks>
public static class IncomingEnvelope
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>Decodes the text of a header's value, and refuses bytes that are not UTF-8.</summary>
    /// <remarks>
    /// A mapping decodes through it each header value that it judges or passes to
    /// <see cref="Read"/>, because replacing invalid bytes could turn one value into another, such
    /// as one tenant key into another. Trace context is diagnostic and never refuses a delivery, so
    /// it is not decoded through this method.
    /// </remarks>
    /// <param name="value">The value's bytes.</param>
    /// <param name="reason">The reason that a refusal reports, which names the part of the envelope
    /// that the header holds.</param>
    /// <returns>The text.</returns>
    /// <exception cref="MessageEnvelopeException">The bytes are not UTF-8; the inner exception can
    /// quote a fragment of them.</exception>
    public static string DecodeText(ReadOnlySpan<byte> value, MessageEnvelopeFailure reason)
    {
        try
        {
            return StrictUtf8.GetString(value);
        }
        catch (DecoderFallbackException failure)
        {
            throw new MessageEnvelopeException(reason, failure);
        }
    }

    /// <summary>Parses a delivery's body and returns the message with the values that the mapping
    /// read from the delivery's headers.</summary>
    /// <remarks>
    /// The body is judged first. One that is not JSON, or is JSON <c>null</c>, is refused as
    /// <see cref="MessageEnvelopeFailure.InvalidPayload"/>, and so is a payload that breaks an
    /// admission rule of <see cref="IncomingMessage"/>. A value that <see cref="IncomingMessage"/>
    /// refuses is reported as <see cref="MessageEnvelopeFailure.InvalidText"/>. The mapping therefore
    /// refuses a message ID, a producer and a schema version itself, each with its own reason,
    /// before it calls this method.
    /// </remarks>
    /// <param name="body">The delivery's body, the UTF-8 text of the payload, which is not used after
    /// the call.</param>
    /// <param name="messageId">The ID of the delivery, not empty.</param>
    /// <param name="producerKey">The producer's key, which the mapping compared with the
    /// delivery's.</param>
    /// <param name="messageName">The name that the delivery gives, or null when it has none, which is
    /// refused.</param>
    /// <param name="schemaVersion">The positive version of the message's contract.</param>
    /// <param name="tenantKey">The tenant, or null.</param>
    /// <param name="correlationId">The conversation's ID, or null.</param>
    /// <param name="causationId">The ID of the immediate cause, or null.</param>
    /// <param name="traceParent">The sender's W3C trace parent, or null.</param>
    /// <param name="traceState">The W3C trace state of that parent, or null.</param>
    /// <returns>The message, with its own copy of the payload.</returns>
    /// <exception cref="MessageEnvelopeException">The body or a value is refused; the inner exception
    /// can quote a fragment of it.</exception>
    public static IncomingMessage Read(
        ReadOnlyMemory<byte> body,
        Guid messageId,
        string producerKey,
        string? messageName,
        int schemaVersion,
        string? tenantKey,
        string? correlationId,
        string? causationId,
        string? traceParent,
        string? traceState
    )
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Null)
                throw new JsonException("A message requires a non-null JSON payload.");

            return new(
                messageId,
                producerKey,
                messageName!,
                schemaVersion,
                document.RootElement,
                tenantKey,
                correlationId,
                causationId,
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
}
