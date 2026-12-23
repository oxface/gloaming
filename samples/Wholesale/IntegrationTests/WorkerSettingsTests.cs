using System.Globalization;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker;
using Microsoft.Extensions.Configuration;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// Protects: how the Worker reads the settings of its reservation operator commands.
public sealed class WorkerSettingsTests
{
    private static readonly Guid Order = Guid.Parse("40800000-0000-0000-0000-000000000001");
    private static readonly Guid First = Guid.Parse("40800000-0000-0000-0000-000000000002");
    private static readonly Guid Second = Guid.Parse("40800000-0000-0000-0000-000000000003");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // No two values are equal, so a value read from its neighbour's key changes the request.
    [Fact]
    public async Task ReservationRequest_FromDistinctSettings_KeepsEachValueInItsPlace() =>
        Assert.Equal(
            new StartStockReservationOrder(Order, new(First, 3, 1.5m), new(Second, 4, 2.5m)),
            await StartAsync(Settings())
        );

    [Fact]
    public async Task Quantity_WhenAbsent_TakesTheTransportDefault()
    {
        var settings = Settings();
        settings.Remove("FirstQuantity");
        settings.Remove("SecondQuantity");

        var request = await StartAsync(settings, defaultQuantity: 7);

        Assert.Equal((7m, 7m), (request.First.Quantity, request.Second.Quantity));
    }

    [Theory]
    [InlineData("OrderId", "")]
    [InlineData("FirstStockId", "not-a-guid")]
    [InlineData("SecondStockId", "not-a-guid")]
    [InlineData("FirstVersion", "two")]
    [InlineData("SecondVersion", "two")]
    [InlineData("FirstQuantity", " ")]
    [InlineData("SecondQuantity", " ")]
    [InlineData("FirstQuantity", "1,5")]
    [InlineData("SecondQuantity", "1,5")]
    public async Task Setting_WhenBlankOrMalformed_IsRefusedByItsOwnKey(string key, string value)
    {
        var settings = Settings();
        settings[key] = value;

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StartAsync(settings)
        );

        // The key is what an operator acts on; the rest of the message is free to change.
        Assert.Contains(key, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quantity_UnderACommaDecimalCulture_IsReadInvariantly()
    {
        var ambient = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Assert.Equal("1,5", 1.5m.ToString(CultureInfo.CurrentCulture));
            Assert.Equal(1.5m, (await StartAsync(Settings())).First.Quantity);
        }
        finally
        {
            CultureInfo.CurrentCulture = ambient;
        }
    }

    // Shells and CI runners set ID; only the Inventory operation reads that key.
    [Fact]
    public async Task IdVariable_WhenUnrelatedToTheCommand_DoesNotStopIt()
    {
        var orders = new RecordedOrders();
        var options = Bind(new() { ["ID"] = "ubuntu", ["OrderId"] = Order.ToString("D") });

        await ReservationOrderCommands.Read(options)(orders, Token);

        Assert.Equal(Order, orders.ReadOrder);
    }

    private static Dictionary<string, string?> Settings() =>
        new()
        {
            ["OrderId"] = Order.ToString("D"),
            ["FirstStockId"] = First.ToString("D"),
            ["FirstVersion"] = "3",
            ["FirstQuantity"] = "1.5",
            ["SecondStockId"] = Second.ToString("D"),
            ["SecondVersion"] = "4",
            ["SecondQuantity"] = "2.5",
        };

    private static async Task<StartStockReservationOrder> StartAsync(
        Dictionary<string, string?> settings,
        decimal defaultQuantity = 1
    )
    {
        var orders = new RecordedOrders();
        await ReservationOrderCommands.Start(Bind(settings), defaultQuantity)(orders, Token);
        return orders.Started!;
    }

    private static WorkerOptions Bind(Dictionary<string, string?> settings) =>
        WorkerOptions.Bind(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

    private sealed class RecordedOrders : IStockReservationOrders
    {
        private static readonly StockReservationOrder Accepted = new(
            Order,
            StockReservationOrderStatus.AwaitingFirst,
            1,
            Guid.Empty,
            Guid.Empty,
            null,
            null
        );

        internal StartStockReservationOrder? Started { get; private set; }
        internal Guid ReadOrder { get; private set; }

        public Task<StockReservationOrder> StartAsync(
            StartStockReservationOrder request,
            CancellationToken cancellationToken
        )
        {
            Started = request;
            return Task.FromResult(Accepted);
        }

        public Task<StockReservationOrder?> ReadAsync(
            Guid orderId,
            CancellationToken cancellationToken
        )
        {
            ReadOrder = orderId;
            return Task.FromResult<StockReservationOrder?>(Accepted);
        }

        public Task<StockReservationOrder> RetryCompensationAsync(
            Guid orderId,
            Guid operationId,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }
}
