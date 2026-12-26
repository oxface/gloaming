using System.Text.Json;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.ReservationOrders;

namespace Gloaming.Samples.Wholesale.Tests.Domain;

// Protects: stored reservation workflow statuses.
public sealed class ReservationStateTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(StockReservationOrderStatus.AwaitingFirst, 1)]
    [InlineData(StockReservationOrderStatus.AwaitingSecond, 2)]
    [InlineData(StockReservationOrderStatus.Reserved, 3)]
    [InlineData(StockReservationOrderStatus.Releasing, 4)]
    [InlineData(StockReservationOrderStatus.Compensated, 5)]
    [InlineData(StockReservationOrderStatus.Declined, 6)]
    [InlineData(StockReservationOrderStatus.NeedsAttention, 7)]
    public void StoredStatus_OfEachKind_IsWrittenAsItsNumberAndReadBack(
        StockReservationOrderStatus status,
        int number
    )
    {
        var state = ReservationState.Create(
            new(Guid.NewGuid(), new(Guid.NewGuid(), 1, 2), new(Guid.NewGuid(), 1, 3))
        ) with
        {
            Status = status,
        };
        var payload = JsonSerializer.SerializeToElement(state, Json);

        Assert.Equal(number, payload.GetProperty("status").GetInt32());
        Assert.Equal(state, payload.Deserialize<ReservationState>(Json));
    }

    [Theory]
    [InlineData("{\"status\":0}")]
    [InlineData("{\"status\":999}")]
    [InlineData("{}")]
    public void StoredStatus_UndefinedOrMissing_IsRejectedOnRead(string json) =>
        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<ReservationState>(json, Json)
        );
}
