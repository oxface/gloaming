using System.Text.Json;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.ReservationOrders;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Domain;

// Protects: stored reservation workflow statuses.
public sealed class ReservationStateTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void DefinedPersistedStatusesKeepTheirNumericRepresentation()
    {
        var state = ReservationState.Create(
            new(Guid.NewGuid(), new(Guid.NewGuid(), 1, 2), new(Guid.NewGuid(), 1, 3))
        ) with
        {
            Status = StockReservationOrderStatus.Compensated,
        };
        var payload = JsonSerializer.SerializeToElement(state, Json);

        Assert.Equal(5, payload.GetProperty("status").GetInt32());
        Assert.Equal(state, payload.Deserialize<ReservationState>(Json));
    }

    [Theory]
    [InlineData("{\"status\":0}")]
    [InlineData("{\"status\":999}")]
    [InlineData("{}")]
    public void UndefinedOrMissingPersistedStatusFailsBeforeReturningState(string json) =>
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<ReservationState>(json, Json)
        );
}
