using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: EventSourcing with the Messaging inbox and outbox in one transaction.
// Protects: stock reservation receipts.
public sealed class ReservationFailureTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, "receipt")]
    [InlineData(false, "event")]
    [InlineData(false, "outcome")]
    [InlineData(false, "completion")]
    [InlineData(true, "receipt")]
    [InlineData(true, "event")]
    [InlineData(true, "outcome")]
    [InlineData(true, "completion")]
    public async Task ReserveOrRelease_WhenAnInventoryWriteFails_CommitsNothingAndCanBeRetried(
        bool release,
        string fault
    )
    {
        await using var proof = new ReservationProof(
            await WorkflowProof.CreateAsync(postgres, rabbit, Token)
        );
        Guid first = await proof.Workflow.SeedAsync(Token);
        Guid second = await proof.Workflow.SeedAsync(Token);
        var order = await proof.StartAsync(ReservationTests.Request(first, second, 6), Token);
        if (release)
        {
            await proof.StepAsync(Token);
            await proof.StepAsync(Token);
        }

        Assert.Equal(
            OutboxDispatchResult.Published,
            await proof.Workflow.DispatchAsync<SalesDbContext>(Token)
        );
        var scopes = proof.Workflow.Services.GetRequiredService<IServiceScopeFactory>();
        Assert.True(
            release
                ? await proof.Workflow.Broker.ReceiveReleaseAsync(scopes, Token)
                : await proof.Workflow.Broker.ReceiveReservationAsync(scopes, Token)
        );
        string table = fault switch
        {
            "receipt" => "stock_reservations",
            "event" => "events",
            "outcome" => "outbox_messages",
            _ => "inbox_messages",
        };
        string predicate = fault switch
        {
            "receipt" => release ? "NOT \"Released\"" : "\"Quantity\" < 0",
            "completion" => "processed_at IS NULL",
            _ => "false",
        };
        await Sql.ExecuteAsync(
            proof.Workflow.InventoryConnection,
            $"ALTER TABLE inventory.{table} ADD CONSTRAINT injected_fault CHECK ({predicate}) NOT VALID",
            Token
        );
        // The outcome is inserted into the outbox at once, so its failure is the provider's own.
        if (fault is "completion" or "outcome")
        {
            var failure = Assert.IsType<PostgresException>(
                await RecordedFailures.OfAsync(() =>
                    proof.Workflow.ProcessAsync<InventoryDbContext>(
                        StockReservationAdmission.Subscription,
                        Token
                    )
                )
            );
            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        }
        else
            Assert.IsAssignableFrom<DbUpdateException>(
                await RecordedFailures.OfAsync(() =>
                    proof.Workflow.ProcessAsync<InventoryDbContext>(
                        StockReservationAdmission.Subscription,
                        Token
                    )
                )
            );
        var state = await proof.StockAsync(first, Token);
        Assert.Equal(release ? 3 : 2, state.Version);
        Assert.Equal(release ? 2 : 0, state.Reserved);
        Assert.Equal(
            release ? 2 : 0,
            await Sql.CountAsync(
                proof.Workflow.InventoryConnection,
                "SELECT count(*) FROM inventory.stock_reservations",
                Token
            )
        );
        Assert.Equal(
            release ? 2 : 0,
            await Sql.CountAsync(
                proof.Workflow.InventoryConnection,
                "SELECT count(*) FROM inventory.outbox_messages",
                Token
            )
        );
        Assert.Equal(
            1,
            await Sql.CountAsync(
                proof.Workflow.InventoryConnection,
                "SELECT count(*) FROM inventory.inbox_messages WHERE processed_at IS NULL",
                Token
            )
        );
        Assert.Equal(
            release
                ? StockReservationOrderStatus.Releasing
                : StockReservationOrderStatus.AwaitingFirst,
            (await proof.ReadAsync(order.OrderId, Token))!.Status
        );
        await Sql.ExecuteAsync(
            proof.Workflow.InventoryConnection,
            $"ALTER TABLE inventory.{table} DROP CONSTRAINT injected_fault",
            Token
        );
        await RedriveAsync<InventoryDbContext>(
            proof,
            StockReservationAdmission.Subscription,
            Token
        );
        await proof.ReplyAsync(Token);
        Assert.Equal(
            release
                ? StockReservationOrderStatus.Compensated
                : StockReservationOrderStatus.AwaitingSecond,
            (await proof.ReadAsync(order.OrderId, Token))!.Status
        );
        Assert.Equal(release ? 0 : 2, (await proof.StockAsync(first, Token)).Reserved);
    }

    internal static async Task RedriveAsync<TDatabase>(
        ReservationProof proof,
        string subscription,
        CancellationToken token
    )
        where TDatabase : DbContext
    {
        await Wait.EventuallyAsync(
            async waiting =>
                await proof.Workflow.ProcessAsync<TDatabase>(subscription, waiting)
                == InboxProcessingResult.Processed,
            TimeSpan.FromSeconds(30),
            token
        );
    }
}
