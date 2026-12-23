using System.Text.Json;
using System.Text.Json.Serialization;
using Gloaming.Json;

namespace Gloaming.Messaging;

// The retained notice format. Every property name is fixed here, independently of
// the public OutgoingMessage shape, so a public rename cannot change stored text under protocol 1.
internal sealed record ContributionEnvelope(
    [property: JsonPropertyName("Protocol")] int Protocol,
    [property: JsonPropertyName("Message")] ContributionEnvelope.StoredMessage? Message
)
{
    // Two retained wrapper objects surround the admitted payload (ADR 0034).
    internal static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = JsonAdmission.MaximumDepth + 2,
    };

    internal static string Write(OutgoingMessage message) =>
        JsonSerializer.Serialize(
            new ContributionEnvelope(
                1,
                new(
                    message.MessageId,
                    message.RouteKey,
                    message.MessageName,
                    message.SchemaVersion,
                    message.Payload,
                    message.TenantKey,
                    message.CorrelationId,
                    message.CausationId,
                    message.TraceParent,
                    message.TraceState
                )
            ),
            Json
        );

    internal static OutgoingMessage Read(string text)
    {
        var envelope = JsonSerializer.Deserialize<ContributionEnvelope>(text, Json);
        if (envelope?.Protocol != 1 || envelope.Message is not { } message)
            throw new InvalidDataException("Unsupported retained contribution notice.");

        return new(
            message.MessageId,
            message.RouteKey!,
            message.MessageName!,
            message.SchemaVersion,
            message.Payload,
            message.TenantKey,
            message.CorrelationId,
            message.CausationId,
            message.TraceParent,
            message.TraceState
        );
    }

    internal sealed record StoredMessage(
        [property: JsonPropertyName("MessageId")] Guid MessageId,
        [property: JsonPropertyName("RouteKey")] string? RouteKey,
        [property: JsonPropertyName("MessageName")] string? MessageName,
        [property: JsonPropertyName("SchemaVersion")] int SchemaVersion,
        [property: JsonPropertyName("Payload")] JsonElement Payload,
        [property: JsonPropertyName("TenantKey")] string? TenantKey,
        [property: JsonPropertyName("CorrelationId")] string? CorrelationId,
        [property: JsonPropertyName("CausationId")] string? CausationId,
        [property: JsonPropertyName("TraceParent")] string? TraceParent,
        [property: JsonPropertyName("TraceState")] string? TraceState
    );
}
