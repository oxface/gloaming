using System.Text.Json;
using System.Text.Json.Nodes;
using Gloaming.Events.Serialization;

namespace Gloaming.Samples.Wholesale.Tests.Scenarios.EventPersistence;

// The files in Fixtures/Inventory supply the envelopes; this scenario supplies the stream metadata.
// The history opens a stock position, then receives 10.125 and, with a delivery reference, 2.875.
// The upcasting tests read received.v2.json, the first receipt with receivedQuantity for quantity.
// The payloads belong to Wholesale Inventory, not to the reusable codec.
public static class FixtureHistories
{
    public static readonly Guid StreamId = Guid.Parse("e5060000-0000-0000-0000-000000000001");
    public static readonly DateTimeOffset OpenedAt = new(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset FirstChangeAt = OpenedAt.AddSeconds(10);
    public static readonly DateTimeOffset LastStockChangeAt = OpenedAt.AddSeconds(20);

    public static (SerializedEvent Event, DateTimeOffset RecordedAt)[] Inventory(
        string directory,
        decimal multiplier = 1
    ) =>
        [
            (Read(directory, "Inventory/opened.v1.json", multiplier), OpenedAt),
            (Read(directory, "Inventory/received.v1.json", multiplier), FirstChangeAt),
            (Read(directory, "Inventory/received-second.v1.json", multiplier), LastStockChangeAt),
        ];

    private static SerializedEvent Read(string directory, string path, decimal multiplier)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, path)));
        JsonElement envelope = document.RootElement;
        JsonElement payload = envelope.GetProperty("payload").Clone();
        if (multiplier != 1 && payload.TryGetProperty("quantity", out var quantity))
        {
            var modified = JsonNode.Parse(payload.GetRawText())!;
            modified["quantity"] = quantity.GetDecimal() * multiplier;
            payload = JsonSerializer.SerializeToElement(modified);
        }

        return new SerializedEvent(
            envelope.GetProperty("eventName").GetString()!,
            envelope.GetProperty("schemaVersion").GetInt32(),
            payload
        );
    }
}
