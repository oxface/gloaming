using System.Text.Json.Serialization;

namespace Gloaming.Messaging.WorkflowBehaviour;

public sealed record ResourceReply(
    [property: JsonRequired] Guid ResourceId,
    [property: JsonRequired] bool Succeeded
);
