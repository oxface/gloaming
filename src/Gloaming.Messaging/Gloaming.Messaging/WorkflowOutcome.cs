using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gloaming.Messaging;

internal sealed record WorkflowOutcome(
    [property: JsonRequired] string ProducerKey,
    [property: JsonRequired] string MessageName,
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] JsonElement Payload
)
{
    internal bool Matches(IncomingMessage reply) =>
        ProducerKey == reply.ProducerKey
        && MessageName == reply.MessageName
        && SchemaVersion == reply.SchemaVersion
        && JsonElement.DeepEquals(Payload, reply.Payload);
}
