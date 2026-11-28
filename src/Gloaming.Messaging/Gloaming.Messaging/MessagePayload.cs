using System.Text.Json;

namespace Gloaming.Messaging;

internal static class MessagePayload
{
    internal static JsonElement Clone(JsonElement payload)
    {
        // Match the retained inbox/outbox readers even when the producer parsed or
        // serialized its document with a larger limit. Reject before durable intake.
        using var document = JsonDocument.Parse(payload.GetRawText());
        return document.RootElement.Clone();
    }
}
