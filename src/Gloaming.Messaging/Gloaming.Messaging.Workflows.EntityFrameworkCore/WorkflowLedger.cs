using System.Text.Json;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

internal static class WorkflowLedger
{
    // The array, operation and outcome add three containers around a 64-level reply.
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 67,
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
