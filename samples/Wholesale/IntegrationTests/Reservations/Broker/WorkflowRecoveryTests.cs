using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Broker;

// Composes: the Messaging inbox and outbox, RabbitMQ and EventSourcing across processes.
// Protects: stock-issue request concurrency and deadlines.
public sealed class WorkflowRecoveryTests(PostgreSqlFixture postgres, RabbitMqFixture rabbit)
    : IClassFixture<PostgreSqlFixture>,
        IClassFixture<RabbitMqFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static StartStockIssueRequest Request(Guid stock, bool expired = false) =>
        new(Guid.NewGuid(), stock, 2, 1, DateTimeOffset.UtcNow.AddMinutes(expired ? -5 : 5));

    // After the finite setup role, stock from the restricted `seed` role lets the broker `run` role
    // issue a request, and `run` completes a compensated reservation, on the restricted logins.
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
        // The same command on the restricted logins seeds the stock the request expects.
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

        var request = await proof.StartAsync(Request(Guid.Parse(stock)), token);
        var reservations = new ReservationProof(proof);
        Guid first = await proof.SeedAsync(token),
            second = await proof.SeedAsync(token);
        // The second line asks for more than its stock, so the order is compensated.
        var order = await reservations.StartAsync(
            ReservationTests.Request(first, second, 6),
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
                (await proof.ReadAsync(request.RequestId, token))!.Status
                    is StockIssueRequestStatus.Issued
                        or StockIssueRequestStatus.Declined
                && (await reservations.ReadAsync(order.OrderId, token))!.Status
                    == StockReservationOrderStatus.Compensated,
            token
        );
        await worker.StopAsync(token);
        // Declined would mean Inventory did not hold the seeded stock at the expected version.
        Assert.Equal(
            StockIssueRequestStatus.Issued,
            (await proof.ReadAsync(request.RequestId, token))!.Status
        );
    }

    // The `run` role's deadline poller flags an expired request while Inventory cannot take the
    // command, and the late refusal still resolves it once intake resumes.
    [Fact]
    public async Task RunHostFlagsAnExpiredRequestAndALateRefusalStillResolvesIt()
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(60));
        var token = bounded.Token;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        // No stock is seeded, so Inventory refuses the command as NotFound once it can take it.
        var started = await proof.StartAsync(Request(Guid.NewGuid(), expired: true), token);
        await using var owner = new Npgsql.NpgsqlConnection(proof.InventoryConnection);
        await owner.OpenAsync(token);
        await using var blocking = await owner.BeginTransactionAsync(token);
        await using (
            var command = new Npgsql.NpgsqlCommand(
                "LOCK TABLE inventory.inbox_messages IN SHARE ROW EXCLUSIVE MODE",
                owner,
                blocking
            )
        )
            await command.ExecuteNonQueryAsync(token);

        await using var worker = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "run"
        );
        await WorkflowProof.EventuallyAsync(
            async () =>
                (await proof.ReadAsync(started.RequestId, token))!.Status
                == StockIssueRequestStatus.NeedsAttention,
            token
        );
        await blocking.RollbackAsync(token);
        await WorkflowProof.EventuallyAsync(
            async () =>
                (await proof.ReadAsync(started.RequestId, token))!.Status
                == StockIssueRequestStatus.Declined,
            token
        );
        await worker.StopAsync(token);
        Assert.Equal(
            StockIssueRefusal.NotFound,
            (await proof.ReadAsync(started.RequestId, token))!.Refusal
        );
    }

    [Theory]
    [InlineData("run")]
    [InlineData("seed")]
    [InlineData("start")]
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
            "--RequestId",
            Guid.NewGuid().ToString("D"),
            "--ReplyDeadline",
            "2030-01-01T00:00:00Z",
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
                "SELECT (SELECT count(*) FROM sales.stock_issue_requests) + (SELECT count(*) FROM sales.workflow_instances)",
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
        var started = await proof.StartAsync(Request(Guid.NewGuid()), token);
        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.InventoryConnection,
            insert: true,
            token,
            table: "inventory.inbox_messages"
        );
        await using var worker = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "run"
        );
        await barrier.WaitForAdvisoryAsync(1, token);
        await proof.PublishStockIssueReplyAsync(WorkflowProof.Recorded(started), token);
        await WorkflowProof.EventuallyAsync(
            async () =>
                (await proof.ReadAsync(started.RequestId, token))!.Status
                == StockIssueRequestStatus.Issued,
            token
        );

        // No shutdown bound is promised, so the stop waits on the test's own deadline.
        await worker.StopAsync(token);
        const string count = "SELECT count(*) FROM inventory.inbox_messages";
        Assert.Equal(0, await WorkflowProof.CountAsync(proof.InventoryConnection, count, token));
        await barrier.ReleaseAsync(token);

        var scopes = proof.Services.GetRequiredService<IServiceScopeFactory>();
        await WorkflowProof.EventuallyAsync(
            () => proof.Broker.ReceiveCommandAsync(scopes, token),
            token
        );
        Assert.Equal(1, await WorkflowProof.CountAsync(proof.InventoryConnection, count, token));
    }

    [Fact]
    public async Task CompetingStartsCommitOneCommandAndFreshRetryReturnsTheWinner()
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var token = bounded.Token;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        var input = Request(Guid.NewGuid());
        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.SalesConnection,
            insert: true,
            token
        );
        Task<Exception?> first = CaptureAsync(async () => _ = await proof.StartAsync(input, token));
        Task<Exception?> second = CaptureAsync(async () =>
            _ = await proof.StartAsync(input, token)
        );
        await barrier.WaitForAdvisoryAsync(2, token);
        await barrier.ReleaseAsync(token);
        var attempts = await Task.WhenAll(first, second);
        Assert.Single(attempts, failure => failure is null);
        Assert.IsType<DbUpdateException>(Assert.Single(attempts, failure => failure is not null));
        var winner = await proof.ReadAsync(input.RequestId, token);
        Assert.Equal(winner, await proof.StartAsync(input, token));
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
                proof.SalesConnection,
                "SELECT count(*) FROM sales.outbox_messages",
                token
            )
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompetingDeadlineAndReplyRetryWithoutOverwritingActualOutcome(
        bool deadlineFirst
    )
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var token = bounded.Token;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        var started = await proof.StartAsync(Request(Guid.NewGuid(), expired: true), token);
        await proof.IntakeAsync(WorkflowProof.Recorded(started), token);
        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.SalesConnection,
            insert: false,
            token
        );
        Task<Exception?> first = deadlineFirst
            ? CaptureAsync(async () => _ = await proof.ExpireAsync(token))
            : RecordedFailures.OrNullAsync(() =>
                proof.ProcessAsync<SalesDbContext>(StockIssueReplyAdmission.Subscription, token)
            );
        await barrier.WaitForAdvisoryAsync(1, token);
        Task<Exception?> second = deadlineFirst
            ? RecordedFailures.OrNullAsync(() =>
                proof.ProcessAsync<SalesDbContext>(StockIssueReplyAdmission.Subscription, token)
            )
            : CaptureAsync(async () => _ = await proof.ExpireAsync(token));
        await barrier.WaitForRowWriterAsync(token);
        await barrier.ReleaseAsync(token);
        Assert.Null(await first);
        Assert.IsType<DbUpdateConcurrencyException>(await second);
        if (deadlineFirst)
        {
            Assert.Equal(
                StockIssueRequestStatus.NeedsAttention,
                (await proof.ReadAsync(started.RequestId, token))!.Status
            );
            await WorkflowProof.SqlAsync(
                proof.SalesConnection,
                "UPDATE sales.inbox_messages SET available_at = clock_timestamp()",
                token
            );
            Assert.Equal(
                InboxProcessingResult.Processed,
                await proof.ProcessAsync<SalesDbContext>(
                    StockIssueReplyAdmission.Subscription,
                    token
                )
            );
        }

        Assert.Equal(0, await proof.ExpireAsync(token));
        Assert.Equal(
            StockIssueRequestStatus.Issued,
            (await proof.ReadAsync(started.RequestId, token))!.Status
        );
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
                proof.SalesConnection,
                "SELECT count(*) FROM sales.inbox_messages WHERE processed_at IS NOT NULL",
                token
            )
        );
    }

    [Fact]
    public async Task CompetingSemanticRepliesLockDifferentInboxRowsButResolveProgressOnce()
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(30));
        var token = bounded.Token;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        var started = await proof.StartAsync(Request(Guid.NewGuid()), token);
        await proof.IntakeAsync(WorkflowProof.Recorded(started), token);
        await proof.IntakeAsync(WorkflowProof.Recorded(started), token);
        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.SalesConnection,
            insert: false,
            token
        );
        Task<Exception?> first = RecordedFailures.OrNullAsync(() =>
            proof.ProcessAsync<SalesDbContext>(StockIssueReplyAdmission.Subscription, token)
        );
        await barrier.WaitForAdvisoryAsync(1, token);
        Task<Exception?> second = RecordedFailures.OrNullAsync(() =>
            proof.ProcessAsync<SalesDbContext>(StockIssueReplyAdmission.Subscription, token)
        );
        await barrier.WaitForRowWriterAsync(token);
        await barrier.ReleaseAsync(token);
        Assert.Null(await first);
        Assert.IsType<DbUpdateConcurrencyException>(await second);
        await WorkflowProof.SqlAsync(
            proof.SalesConnection,
            "UPDATE sales.inbox_messages SET available_at = clock_timestamp()",
            token
        );
        Assert.Equal(
            InboxProcessingResult.Processed,
            await proof.ProcessAsync<SalesDbContext>(StockIssueReplyAdmission.Subscription, token)
        );
        Assert.Equal(2, (await proof.ReadAsync(started.RequestId, token))!.Version);
        Assert.Equal(
            2,
            await WorkflowProof.CountAsync(
                proof.SalesConnection,
                "SELECT count(*) FROM sales.inbox_messages WHERE processed_at IS NOT NULL",
                token
            )
        );
    }

    private static async Task<Exception?> CaptureAsync(Func<Task> operation)
    {
        try
        {
            await operation();
            return null;
        }
        catch (Exception failure)
        {
            return failure;
        }
    }
}
