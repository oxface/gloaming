using System.Text.Json.Serialization;

namespace Gloaming.Messaging.WorkflowDeploymentProof;

internal sealed record ExportState(
    [property: JsonRequired] Guid ExportId,
    [property: JsonRequired] string Format,
    [property: JsonRequired] string Phase
);
