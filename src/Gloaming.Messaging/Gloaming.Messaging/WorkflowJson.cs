using System.Text.Json;
using Gloaming.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging;

// The stored JSON text of a workflow row. Input and state are read back at the admission depth.
// Every value that can no longer be read is InvalidDataException; the reader's own error, which can
// quote a fragment of the value, is its inner exception.
internal static class WorkflowJson
{
    // The document, its array, the operation and the outcome add four containers around an admitted
    // reply payload (ADR 0034).
    private static readonly JsonSerializerOptions Ledger = new()
    {
        MaxDepth = JsonAdmission.MaxDepth + 4,
    };

    internal static JsonElement ReadInput(RetainedWorkflow row) =>
        Parse(row, "initial input", row.InitialInput);

    internal static TState ReadState<TState>(RetainedWorkflow row, JsonSerializerOptions options)
        where TState : class
    {
        const string Part = "state";
        var stored = Parse(row, Part, row.State);
        // Only a JsonException is about the stored value here: an ArgumentException comes from the
        // consumer's own state type.
        try
        {
            if (stored.Deserialize<TState>(options) is { } state)
                return state;
        }
        catch (JsonException error)
        {
            throw Unreadable(row, Part, error);
        }

        throw Unreadable(row, Part, null);
    }

    internal static List<WorkflowOperation> ReadLedger(RetainedWorkflow row)
    {
        const string Part = "operation ledger";
        try
        {
            if (
                JsonSerializer.Deserialize<StoredLedger>(row.Operations, Ledger)
                    is { Protocol: 1, Operations: { } operations }
                && !operations.Contains(null!)
            )
                return operations;
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            throw Unreadable(row, Part, error);
        }

        throw Unreadable(row, Part, null);
    }

    internal static string WriteLedger(List<WorkflowOperation> operations) =>
        JsonSerializer.Serialize(new StoredLedger(1, operations), Ledger);

    // Text with half a surrogate pair, which SQL Server can store, is an ArgumentException.
    private static JsonElement Parse(RetainedWorkflow row, string part, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(
                text,
                new JsonDocumentOptions { MaxDepth = JsonAdmission.MaxDepth }
            );
            return document.RootElement.Clone();
        }
        catch (Exception error) when (error is ArgumentException or JsonException)
        {
            throw Unreadable(row, part, error);
        }
    }

    private static InvalidDataException Unreadable(
        RetainedWorkflow row,
        string part,
        Exception? error
    ) =>
        new(
            $"The stored {part} of workflow {row.Id} of type {row.WorkflowType} cannot be read.",
            error
        );

    private sealed record StoredLedger(int Protocol, List<WorkflowOperation>? Operations);
}
