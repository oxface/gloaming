using System.Text.Json;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

internal static class WorkflowLedger
{
    // The array, operation and outcome add three containers around an admitted reply payload
    // (ADR 0034).
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = JsonAdmission.MaximumDepth + 3,
    };

    internal static JsonElement Read(string text)
    {
        using var document = JsonDocument.Parse(
            text,
            new JsonDocumentOptions { MaxDepth = Json.MaxDepth }
        );
        return document.RootElement.Clone();
    }

    // Stores the ledger as JSON text and reads it back with the ledger's depth.
    internal sealed class Converter()
        : ValueConverter<JsonElement, string>(value => value.GetRawText(), text => Read(text));
}
