using System.Text.Json.Serialization;

namespace Gloaming.Messaging;

// Wire names, request identity and semantic outcomes survive delivery-ID and trace changes.
internal sealed record WorkflowOperation(
    [property: JsonRequired] Guid CommandId,
    [property: JsonRequired] string ContinuationName,
    [property: JsonRequired] string RequestName,
    WorkflowOutcome? Outcome
);
