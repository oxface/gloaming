using System.Text.Json.Serialization;

namespace Gloaming.Messaging.WorkflowDeploymentProof;

internal sealed record PreparedReply(
    [property: JsonRequired] Guid ExportId,
    [property: JsonRequired] bool Succeeded
);
