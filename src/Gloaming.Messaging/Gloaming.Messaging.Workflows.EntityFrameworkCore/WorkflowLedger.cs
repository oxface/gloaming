using System.Text.Json;
using Gloaming.Json;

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
}
