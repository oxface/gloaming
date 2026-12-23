using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Local;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Samples.Wholesale.Tests.Journeys;

// Composes: the Worker's local run role on its restricted logins: Messaging and EventSourcing.
// Protects: received stock is reserved for an order that Sales starts.
public sealed class InventoryTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task ReceivedStock_ReservationStarted_IsReservedByTheWorkers()
    {
        var token = TestContext.Current.CancellationToken;
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, token);

        // Two stock positions, each opened and then received with 5 units.
        Guid first = await proof.SeedAsync(token);
        Guid second = await proof.SeedAsync(token);

        // Sales commits the order and its first command. Inventory has not seen it yet.
        var order = await proof.StartAsync(LocalWorkflowProof.Request(first, second), token);
        Assert.Equal(StockReservationOrderStatus.AwaitingFirst, order.Status);
        Assert.Equal(0, (await proof.StockAsync(first, token)).Reserved);

        // The workers carry commands and replies between the two databases.
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSalesDatabase(proof.SalesLogin);
        builder.Services.AddLocalReservationDemo(
            proof.InventoryLogin,
            DemoOrganizations.Admitted()
        );
        builder.Services.AddLocalReservationWorkers();
        using var workers = builder.Build();
        await workers.StartAsync(token);
        await Wait.EventuallyAsync(
            async waiting =>
                (await proof.ReadAsync(order.OrderId, waiting)).Status
                == StockReservationOrderStatus.Reserved,
            TimeSpan.FromSeconds(30),
            token
        );
        await workers.StopAsync(token);

        // The order took 2 of the 5 units from each position.
        Assert.Equal(2, (await proof.StockAsync(first, token)).Reserved);
        Assert.Equal(2, (await proof.StockAsync(second, token)).Reserved);
        Assert.Equal(5, (await proof.StockAsync(first, token)).OnHand);
    }
}
