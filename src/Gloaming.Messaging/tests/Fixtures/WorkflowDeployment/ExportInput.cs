using System.Text.Json.Serialization;

namespace Gloaming.Messaging.WorkflowDeploymentProof;

internal sealed record ExportInput(
    [property: JsonRequired] Guid ExportId,
    [property: JsonRequired] string Format
);
