using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: Messaging workflows, inbox, outbox and RabbitMQ with EventSourcing.
// Protects: reservation and compensation idempotency.
public sealed class ReservationRecoveryTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
    : IClassFixture<PostgreSqlFixture>,
        IClassFixture<RabbitMqFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompetingSemanticCommandsChangeStockOnceAndFreshRetryReturnsRetainedOutcome(
        bool release
    )
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var token = bounded.Token;
        await using var proof = new ReservationProof(
            await WorkflowProof.CreateAsync(postgres, rabbit, token)
        );
        Guid first = await proof.Workflow.SeedAsync(token);
        Guid second = await proof.Workflow.SeedAsync(token);
        var order = await proof.StartAsync(ReservationTests.Request(first, second, 6), token);
        object command = await proof.PendingReserveAsync(token);
        string name = "inventory.reserve-stock";
        if (release)
        {
            await proof.StepAsync(token);
            await proof.StepAsync(token);
            command = new ReleaseStockReservationV1(order.FirstReservationId);
            name = "inventory.release-reservation";
        }

        await proof.EnqueueAsync(name, command, order.OrderId, token);
        for (int delivery = 0; delivery < 2; delivery++)
        {
            Assert.Equal(
                OutboxDispatchResult.Published,
                await proof.Workflow.DispatchAsync<SalesDbContext>(token)
            );
            var scopes = proof.Workflow.Services.GetRequiredService<IServiceScopeFactory>();
            Assert.True(
                release
                    ? await proof.Workflow.Broker.ReceiveReleaseAsync(scopes, token)
                    : await proof.Workflow.Broker.ReceiveReservationAsync(scopes, token)
            );
        }

        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.Workflow.InventoryConnection,
            false,
            "inventory.event_streams",
            token
        );
        var firstWriter = CaptureAsync(() =>
            proof.Workflow.ProcessAsync<InventoryDbContext>(
                StockReservationAdmission.Subscription,
                token
            )
        );
        await barrier.WaitForAdvisoryAsync(1, token);
        var secondWriter = CaptureAsync(() =>
            proof.Workflow.ProcessAsync<InventoryDbContext>(
                StockReservationAdmission.Subscription,
                token
            )
        );
        await barrier.WaitForRowWriterAsync(token);
        await barrier.ReleaseAsync(token);
        var outcomes = await Task.WhenAll(firstWriter, secondWriter);
        Assert.Single(outcomes, failure => failure is null);
        AssertWriteConflict(Assert.Single(outcomes, failure => failure is not null)!);
        await ReservationFailureTests.RetryAsync<InventoryDbContext>(
            proof,
            StockReservationAdmission.Subscription,
            token
        );
        var stock = await proof.StockAsync(first, token);
        Assert.Equal(release ? 4 : 3, stock.Version);
        Assert.Equal(release ? 0 : 2, stock.Reserved);
        Assert.Equal(
            2,
            await WorkflowProof.CountAsync(
                proof.Workflow.InventoryConnection,
                $"SELECT count(*) FROM inventory.inbox_messages WHERE processed_at IS NOT NULL AND message_name = '{name}'",
                token
            )
        );
    }

    [Fact]
    public async Task CompetingOrdersCannotReserveMoreThanAvailable()
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var token = bounded.Token;
        await using var proof = new ReservationProof(
            await WorkflowProof.CreateAsync(postgres, rabbit, token)
        );
        Guid stock = await proof.Workflow.SeedAsync(token);
        for (int delivery = 0; delivery < 2; delivery++)
        {
            await proof.StartAsync(
                new(Guid.NewGuid(), new(stock, 2, 4), new(Guid.NewGuid(), 2, 1)),
                token
            );
            Assert.Equal(
                OutboxDispatchResult.Published,
                await proof.Workflow.DispatchAsync<SalesDbContext>(token)
            );
            Assert.True(
                await proof.Workflow.Broker.ReceiveReservationAsync(
                    proof.Workflow.Services.GetRequiredService<IServiceScopeFactory>(),
                    token
                )
            );
        }

        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.Workflow.InventoryConnection,
            false,
            "inventory.event_streams",
            token
        );
        var firstWriter = CaptureAsync(() =>
            proof.Workflow.ProcessAsync<InventoryDbContext>(
                StockReservationAdmission.Subscription,
                token
            )
        );
        await barrier.WaitForAdvisoryAsync(1, token);
        var secondWriter = CaptureAsync(() =>
            proof.Workflow.ProcessAsync<InventoryDbContext>(
                StockReservationAdmission.Subscription,
                token
            )
        );
        await barrier.WaitForRowWriterAsync(token);
        await barrier.ReleaseAsync(token);
        var failures = await Task.WhenAll(firstWriter, secondWriter);
        Assert.Single(failures, failure => failure is null);
        AssertWriteConflict(Assert.Single(failures, failure => failure is not null)!);
        await ReservationFailureTests.RetryAsync<InventoryDbContext>(
            proof,
            StockReservationAdmission.Subscription,
            token
        );
        Assert.Equal(4, (await proof.StockAsync(stock, token)).Reserved);
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
                proof.Workflow.InventoryConnection,
                "SELECT count(*) FROM inventory.stock_reservations WHERE \"Decision\" = 1",
                token
            )
        );
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
                proof.Workflow.InventoryConnection,
                "SELECT count(*) FROM inventory.stock_reservations WHERE \"Decision\" = 3",
                token
            )
        );
    }

    [Fact]
    public async Task ConcurrentSecondRefusalsQueueOneCompensationAndCompleteBothDeliveries()
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var token = bounded.Token;
        await using var proof = new ReservationProof(
            await WorkflowProof.CreateAsync(postgres, rabbit, token)
        );
        Guid first = await proof.Workflow.SeedAsync(token);
        Guid second = await proof.Workflow.SeedAsync(token);
        var order = await proof.StartAsync(ReservationTests.Request(first, second, 6), token);
        await proof.StepAsync(token);
        await proof.SendCommandAsync(token);
        var refusal = await proof.PendingReplyAsync(token);
        for (int delivery = 0; delivery < 2; delivery++)
        {
            await proof.IntakeAsync<SalesDbContext>(
                StockReservationReplyAdmission.Subscription,
                ReservationProof.Redelivery(refusal),
                token
            );
        }

        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.Workflow.SalesConnection,
            false,
            "sales.workflow_instances",
            token
        );
        var firstWriter = CaptureAsync(() =>
            proof.Workflow.ProcessAsync<SalesDbContext>(
                StockReservationReplyAdmission.Subscription,
                token
            )
        );
        await barrier.WaitForAdvisoryAsync(1, token);
        var secondWriter = CaptureAsync(() =>
            proof.Workflow.ProcessAsync<SalesDbContext>(
                StockReservationReplyAdmission.Subscription,
                token
            )
        );
        await barrier.WaitForRowWriterAsync(token);
        await barrier.ReleaseAsync(token);
        // The second reply waits for the first turn's row lock, so neither delivery needs a retry.
        Assert.All(await Task.WhenAll(firstWriter, secondWriter), Assert.Null);
        Assert.Equal(
            0,
            await WorkflowProof.CountAsync(
                proof.Workflow.SalesConnection,
                "SELECT count(*) FROM sales.inbox_messages WHERE processed_at IS NULL",
                token
            )
        );
        Assert.Equal(
            StockReservationOrderStatus.Releasing,
            (await proof.ReadAsync(order.OrderId, token))!.Status
        );
        Assert.Equal(3, (await proof.ReadAsync(order.OrderId, token))!.Version);
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
                proof.Workflow.SalesConnection,
                "SELECT count(*) FROM sales.workflow_instances, LATERAL jsonb_array_elements(operations) attempt WHERE attempt->>'requestName' = 'inventory.release-reservation'",
                token
            )
        );
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
                proof.Workflow.SalesConnection,
                "SELECT count(*) FROM sales.outbox_messages WHERE message_name = 'inventory.release-reservation'",
                token
            )
        );
    }

    private static Task<Exception?> CaptureAsync(Func<Task<InboxProcessingResult>> operation) =>
        RecordedFailures.OrNullAsync(operation);

    private static void AssertWriteConflict(Exception failure)
    {
        var update = Assert.IsAssignableFrom<DbUpdateException>(failure);
        if (update is not DbUpdateConcurrencyException)
        {
            // EF may insert an event before the versioned stream UPDATE. The existing
            // per-stream position constraint also arbitrates the race inside the transaction.
            var uniqueness = Assert.IsType<PostgresException>(update.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, uniqueness.SqlState);
        }
    }
}
