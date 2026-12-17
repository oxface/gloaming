using System.Text.Json;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

// Consumer input and state are stored as JSON text, which every provider maps, and read back at
// the admission depth. The converter has its own type, so the mapping check rejects any other
// reader for these columns.
internal sealed class WorkflowDocument()
    : ValueConverter<JsonElement, string>(value => value.GetRawText(), text => Read(text))
{
    private static JsonElement Read(string text)
    {
        using var document = JsonDocument.Parse(
            text,
            new JsonDocumentOptions { MaxDepth = JsonAdmission.MaximumDepth }
        );
        return document.RootElement.Clone();
    }
}
