using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging;

// The stored JSON text of a workflow row. Input and state are read back at the admission depth.
internal static class WorkflowJson
{
    // The array, operation and outcome add three containers around an admitted reply payload
    // (ADR 0034).
    private static readonly JsonSerializerOptions Ledger = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = JsonAdmission.MaximumDepth + 3,
    };

    internal static JsonElement Read(string text)
    {
        using var document = JsonDocument.Parse(
            text,
            new JsonDocumentOptions { MaxDepth = JsonAdmission.MaximumDepth }
        );
        return document.RootElement.Clone();
    }

    internal static List<WorkflowOperation> ReadLedger(string text) =>
        JsonSerializer.Deserialize<List<WorkflowOperation>>(text, Ledger)
        ?? throw new InvalidDataException("Workflow operation ledger must not be null.");

    internal static string WriteLedger(List<WorkflowOperation> operations) =>
        JsonSerializer.Serialize(operations, Ledger);
}
