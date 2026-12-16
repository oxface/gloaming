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
    : IClassFixture<PostgreSqlFixture>,
        IClassFixture<RabbitMqFixture>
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
    public async Task InventoryFailureRollsBackReservationEventOutcomeAndCompletionThenFreshRetryRecovers(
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
        await WorkflowProof.SqlAsync(
            proof.Workflow.InventoryConnection,
            $"ALTER TABLE inventory.{table} ADD CONSTRAINT wf2_failure CHECK ({predicate}) NOT VALID",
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
            await WorkflowProof.CountAsync(
                proof.Workflow.InventoryConnection,
                "SELECT count(*) FROM inventory.stock_reservations",
                Token
            )
        );
        Assert.Equal(
            release ? 2 : 0,
            await WorkflowProof.CountAsync(
                proof.Workflow.InventoryConnection,
                "SELECT count(*) FROM inventory.outbox_messages",
                Token
            )
        );
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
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
        await WorkflowProof.SqlAsync(
            proof.Workflow.InventoryConnection,
            $"ALTER TABLE inventory.{table} DROP CONSTRAINT wf2_failure",
            Token
        );
        await RetryAsync<InventoryDbContext>(proof, StockReservationAdmission.Subscription, Token);
        await proof.ReplyAsync(Token);
        Assert.Equal(
            release
                ? StockReservationOrderStatus.Compensated
                : StockReservationOrderStatus.AwaitingSecond,
            (await proof.ReadAsync(order.OrderId, Token))!.Status
        );
        Assert.Equal(release ? 0 : 2, (await proof.StockAsync(first, Token)).Reserved);
    }

    internal static async Task RetryAsync<TDatabase>(
        ReservationProof proof,
        string subscription,
        CancellationToken token
    )
        where TDatabase : DbContext
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
        bounded.CancelAfter(TimeSpan.FromSeconds(20));
        await WorkflowProof.EventuallyAsync(
            async () =>
                await proof.Workflow.ProcessAsync<TDatabase>(subscription, bounded.Token)
                == InboxProcessingResult.Processed,
            bounded.Token
        );
    }
}
