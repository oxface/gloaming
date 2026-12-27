using System.Text.Json;
using Gloaming.Events.Serialization;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;

namespace Gloaming.Samples.Wholesale.Tests.Domain;

// Composes: Events serialization with the sample's upcaster.
// Protects: a version 1 receipt without a valid quantity is refused, not read as another amount.
public sealed class ReceiptUpcastingTests
{
    // What a rebuild or a read does after a refused event is proven in the library's
    // RebuildBehaviour and EventHistoryReaderBehaviour.
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"quantity\":\"bad\"}")]
    [InlineData("{\"quantity\":null}")]
    public void OldReceipt_WithAnInvalidQuantity_IsRefusedAsAnInvalidPayload(string payload)
    {
        var failure = Assert.Throws<EventDecodingException>(() =>
            StockPositionCodec
                .CreateCodec()
                .Deserialize("inventory.stock-position.received", 1, JsonElement.Parse(payload))
        );

        Assert.Equal(EventDecodingFailure.InvalidPayload, failure.Reason);
        Assert.Equal("inventory.stock-position.received", failure.EventName);
        Assert.Equal(1, failure.SchemaVersion);
        Assert.IsType<JsonException>(failure.InnerException);
    }
}
