using System.Text.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

// Consumer input and state are stored as JSON text, which every provider maps, and read back at
// the admission depth, the operation ledger three levels deeper.
internal sealed class WorkflowDocument(int maximumDepth)
    : ValueConverter<JsonElement, string>(
        value => value.GetRawText(),
        text => Read(text, maximumDepth)
    )
{
    private static JsonElement Read(string text, int maximumDepth)
    {
        using var document = JsonDocument.Parse(
            text,
            new JsonDocumentOptions { MaxDepth = maximumDepth }
        );
        return document.RootElement.Clone();
    }
}
