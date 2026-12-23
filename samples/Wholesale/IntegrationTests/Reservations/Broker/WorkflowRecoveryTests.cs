using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: the Messaging inbox and outbox, RabbitMQ and EventSourcing across processes.
// Protects: the finite setup, restricted roles and shutdown of the workflow host.
public sealed class WorkflowRecoveryTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
    : IClassFixture<PostgreSqlFixture>,
        IClassFixture<RabbitMqFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // After the finite setup role, stock from the restricted `seed` role lets the broker `run` role
    // reserve a first line and compensate it, on the restricted logins.
    [Fact]
    public async Task FiniteSetupProvisionsTheRestrictedRunHostForBothWorkflows()
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(120));
        var token = bounded.Token;
        await using var proof = await WorkflowProof.CreateAsync(
            postgres,
            rabbit,
            token,
            setUp: false
        );
        await using (
            var setup = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                proof.SetupEnvironment,
                "--role",
                "setup"
            )
        )
        {
            Assert.True(await setup.WaitForExitAsync(token) == 0, setup.Output);
        }

        string stock = Guid.NewGuid().ToString("D");
        // Runtime roles hold only the restricted logins; the setup credentials are refused.
        await using (
            var leaked = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                proof.SetupEnvironment,
                "--role",
                "seed",
                "--StockId",
                stock
            )
        )
        {
            Assert.NotEqual(0, await leaked.WaitForExitAsync(token));
        }

        Assert.Equal(
            0,
            await WorkflowProof.CountAsync(
                proof.InventoryConnection,
                "SELECT count(*) FROM inventory.event_streams",
                token
            )
        );
        // The same command on the restricted logins seeds the stock the order's first line expects.
        await using (
            var seed = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                proof.Environment,
                "--role",
                "seed",
                "--StockId",
                stock
            )
        )
        {
            Assert.True(await seed.WaitForExitAsync(token) == 0, seed.Output);
        }

        var reservations = new ReservationProof(proof);
        Guid second = await proof.SeedAsync(token);
        // The second line asks for more than its stock, so the order is compensated.
        var order = await reservations.StartAsync(
            ReservationTests.Request(Guid.Parse(stock), second, 6),
            token
        );
        await using var worker = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "run"
        );
        await WorkflowProof.EventuallyAsync(
            async () =>
                (await reservations.ReadAsync(order.OrderId, token))!.Status
                    is StockReservationOrderStatus.Compensated
                        or StockReservationOrderStatus.Declined,
            token
        );
        await worker.StopAsync(token);
        // Declined would mean Inventory did not hold the seeded stock at the expected version.
        Assert.Equal(
            StockReservationOrderStatus.Compensated,
            (await reservations.ReadAsync(order.OrderId, token))!.Status
        );
    }

    [Theory]
    [InlineData("run")]
    [InlineData("seed")]
    [InlineData("reserve-order")]
    public async Task RuntimeRolesRefuseTheSetupLoginBeforeBusinessWork(string role)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(60));
        var token = bounded.Token;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        // The migrated databases' owner, which is the container's superuser.
        var environment = proof.Environment;
        environment["ConnectionStrings__Sales"] = proof.SalesConnection;
        environment["ConnectionStrings__Inventory"] = proof.InventoryConnection;
        string stock = Guid.NewGuid().ToString("D");
        await using var child = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            environment,
            "--role",
            role,
            "--StockId",
            stock,
            "--OrderId",
            Guid.NewGuid().ToString("D"),
            "--FirstStockId",
            stock,
            "--SecondStockId",
            Guid.NewGuid().ToString("D")
        );
        Assert.NotEqual(0, await child.WaitForExitAsync(token));
        Assert.Equal(
            0,
            await WorkflowProof.CountAsync(
                proof.InventoryConnection,
                "SELECT count(*) FROM inventory.event_streams",
                token
            )
        );
        Assert.Equal(
            0,
            await WorkflowProof.CountAsync(
                proof.SalesConnection,
                "SELECT count(*) FROM sales.workflow_instances",
                token
            )
        );
    }

    [Fact]
    public async Task BlockedCommandIntakeDoesNotHoldUpRepliesAndShutdownRequeuesUncommittedWork()
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(40));
        var token = bounded.Token;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        var reservations = new ReservationProof(proof);
        var started = await reservations.StartAsync(
            ReservationTests.Request(Guid.NewGuid(), Guid.NewGuid()),
            token
        );
        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.InventoryConnection,
            insert: true,
            "inventory.inbox_messages",
            token
        );
        await using var worker = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "run"
        );
        await barrier.WaitForAdvisoryAsync(1, token);
        // A refusal ends the order, so Sales sends no second command to the blocked route.
        await reservations.PublishOutcomeAsync(
            await reservations.FirstOutcomeAsync(
                started.OrderId,
                StockReservationDecision.NotFound,
                token
            ),
            token
        );
        await WorkflowProof.EventuallyAsync(
            async () =>
                (await reservations.ReadAsync(started.OrderId, token))!.Status
                == StockReservationOrderStatus.Declined,
            token
        );

        // No shutdown bound is promised, so the stop waits on the test's own deadline.
        await worker.StopAsync(token);
        const string count = "SELECT count(*) FROM inventory.inbox_messages";
        Assert.Equal(0, await WorkflowProof.CountAsync(proof.InventoryConnection, count, token));
        await barrier.ReleaseAsync(token);

        var scopes = proof.Services.GetRequiredService<IServiceScopeFactory>();
        await WorkflowProof.EventuallyAsync(
            () => proof.Broker.ReceiveReservationAsync(scopes, token),
            token
        );
        Assert.Equal(1, await WorkflowProof.CountAsync(proof.InventoryConnection, count, token));
    }
}
