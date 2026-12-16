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

    [Fact]
    public async Task FiniteSetupSeedAndStartCommandsComposeWithTheWorkerHost()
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
            Assert.Contains(
                "Workflow schemas, queues and logins ready.",
                setup.Output,
                StringComparison.Ordinal
            );
        }

        // Runtime roles hold only the restricted logins; the setup credentials are refused.
        await using (
            var leaked = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                proof.SetupEnvironment,
                "--role",
                "seed",
                "--StockId",
                "8c6e282e-d9ec-455a-8fab-d114c176a7cd"
            )
        )
        {
            Assert.NotEqual(0, await leaked.WaitForExitAsync(token));
            Assert.Contains(
                "Keep credentials other than ConnectionStrings:Sales, ConnectionStrings:Inventory, ConnectionStrings:RabbitMq out of the workflow host.",
                leaked.Output,
                StringComparison.Ordinal
            );
        }

        await using (
            var seed = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                proof.Environment,
                "--role",
                "seed",
                "--StockId",
                "8c6e282e-d9ec-455a-8fab-d114c176a7cd"
            )
        )
            Assert.True(await seed.WaitForExitAsync(token) == 0, seed.Output);

        Guid request = Guid.NewGuid();
        await using (
            var start = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                proof.Environment,
                "--role",
                "start",
                "--RequestId",
                request.ToString("D"),
                "--StockId",
                "8c6e282e-d9ec-455a-8fab-d114c176a7cd",
                "--ReplyDeadline",
                "2030-01-01T00:00:00Z"
            )
        )
        {
            Assert.True(await start.WaitForExitAsync(token) == 0, start.Output);
        }

        Assert.Equal(
            StockIssueRequestStatus.AwaitingReply,
            (await proof.ReadAsync(request, token))!.Status
        );
        await using var worker = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "run"
        );
        await WorkflowProof.EventuallyAsync(
            async () =>
                (await proof.ReadAsync(request, token))!.Status == StockIssueRequestStatus.Issued,
            token
        );
        // The running worker reaches each database only as its restricted login.
        Assert.Equal(
            [TestLogins.Name(proof.SalesLogin)],
            await TestLogins.ObservedAsync(proof.SalesConnection, token)
        );
        Assert.Equal(
            [TestLogins.Name(proof.InventoryLogin)],
            await TestLogins.ObservedAsync(proof.InventoryConnection, token)
        );
        await worker.StopAsync(token);
        await using var read = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "read",
            "--RequestId",
            request.ToString("D")
        );
        Assert.True(await read.WaitForExitAsync(token) == 0, read.Output);
        Assert.Contains(request.ToString("D"), read.Output, StringComparison.Ordinal);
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
        Assert.Contains(
            "login is not restricted to its declared privileges",
            child.Output,
            StringComparison.Ordinal
        );
        Assert.Contains("superuser", child.Output, StringComparison.Ordinal);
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

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        stopping.CancelAfter(TimeSpan.FromSeconds(10));
        await worker.StopAsync(stopping.Token);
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

    [Fact]
    public async Task KilledHostAfterInventoryCommitRecoversRetainedReplyWithoutAnotherStockIssue()
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(60));
        var token = bounded.Token;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        Guid stock = await proof.SeedAsync(token);
        var started = await proof.StartAsync(Request(stock), token);
        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.SalesConnection,
            insert: false,
            token
        );
        await using (
            var worker = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                proof.Environment,
                "--role",
                "run"
            )
        )
        {
            await barrier.WaitForAdvisoryAsync(1, token);
            Assert.Equal(
                3,
                await WorkflowProof.CountAsync(
                    proof.InventoryConnection,
                    "SELECT version FROM inventory.event_streams",
                    token
                )
            );
            await worker.KillAsync(token);
        }

        Assert.Equal(
            StockIssueRequestStatus.AwaitingReply,
            (await proof.ReadAsync(started.RequestId, token))!.Status
        );
        Assert.Equal(
            0,
            await WorkflowProof.CountAsync(
                proof.SalesConnection,
                "SELECT count(*) FROM sales.inbox_messages WHERE processed_at IS NOT NULL",
                token
            )
        );
        await barrier.ReleaseAsync(token);
        await using var recovered = new ChildHost(
            typeof(WorkflowComposition).Assembly,
            proof.Environment,
            "--role",
            "run"
        );
        await WorkflowProof.EventuallyAsync(
            async () =>
                (await proof.ReadAsync(started.RequestId, token))!.Status
                == StockIssueRequestStatus.Issued,
            token
        );
        await recovered.StopAsync(token);
        Assert.Equal(
            3,
            await WorkflowProof.CountAsync(
                proof.InventoryConnection,
                "SELECT version FROM inventory.event_streams",
                token
            )
        );
        Assert.Equal(
            3,
            await WorkflowProof.CountAsync(
                proof.InventoryConnection,
                "SELECT count(*) FROM inventory.events",
                token
            )
        );
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
                proof.SalesConnection,
                "SELECT count(*) FROM sales.outbox_messages",
                token
            )
        );
    }

    [Fact]
    public async Task RestartedHostFindsPersistedExpiredDeadlineAndLateRefusalStillResolves()
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bounded.CancelAfter(TimeSpan.FromSeconds(60));
        var token = bounded.Token;
        await using var proof = await WorkflowProof.CreateAsync(postgres, rabbit, token);
        var started = await proof.StartAsync(Request(Guid.NewGuid(), expired: true), token);
        // Hold Inventory's command inbox so the first process can only flag the overdue state.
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

        await using var barrier = await WorkflowBarrier.HoldAsync(
            proof.SalesConnection,
            insert: false,
            token
        );
        await using (
            var worker = new ChildHost(
                typeof(WorkflowComposition).Assembly,
                proof.Environment,
                "--role",
                "run"
            )
        )
        {
            await barrier.WaitForAdvisoryAsync(1, token);
            await worker.KillAsync(token);
        }

        Assert.Equal(
            StockIssueRequestStatus.AwaitingReply,
            (await proof.ReadAsync(started.RequestId, token))!.Status
        );
        await barrier.ReleaseAsync(token);
        await using var recovered = new ChildHost(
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
        await recovered.StopAsync(token);
        Assert.Equal(
            StockIssueRefusal.NotFound,
            (await proof.ReadAsync(started.RequestId, token))!.Refusal
        );
        Assert.Equal(
            1,
            await WorkflowProof.CountAsync(
                proof.SalesConnection,
                "SELECT count(*) FROM sales.outbox_messages",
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
