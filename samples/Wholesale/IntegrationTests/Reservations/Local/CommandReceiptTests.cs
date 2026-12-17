using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.Workflows;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.ReservationOrders;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Local;

// Composes: CommandReceipts with Messaging workflows and the outbox.
// Protects: reservation signal retries.
public sealed class CommandReceiptTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("0")]
    [InlineData("999")]
    public async Task InvalidWorkflowStatusCannotBeReadOrAdvanceCompensation(string status)
    {
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, Token);
        var order = await PauseAsync(proof);
        await LocalWorkflowProof.SqlAsync(
            proof.Sales,
            "UPDATE sales.workflow_instances SET \"State\" = jsonb_set(\"State\", '{status}', '"
                + status
                + "'::jsonb)",
            Token
        );

        await Assert.ThrowsAsync<JsonException>(() => proof.ReadAsync(order.OrderId, Token));
        await Assert.ThrowsAsync<JsonException>(() =>
            RetryAsync(proof, order.OrderId, Guid.NewGuid())
        );
        await AssertCountsAsync(proof, receipts: 0, requests: 3);
    }

    [Fact]
    public async Task EqualConcurrentRetriesAndAnOldRetryAfterAnotherPauseReturnTheOriginalResult()
    {
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, Token);
        var order = await PauseAsync(proof);
        Guid operationId = Guid.NewGuid();
        var attempts = await Task.WhenAll(
            RetryAsync(proof, order.OrderId, operationId),
            RetryAsync(proof, order.OrderId, operationId)
        );
        Assert.Equal(attempts[0], attempts[1]);
        Assert.Equal(5, attempts[0].Version);
        Assert.Equal(StockReservationOrderStatus.Releasing, attempts[0].Status);
        await AssertCountsAsync(proof, receipts: 1, requests: 4);

        await RefuseReleaseAsync(proof, order.OrderId, order.FirstReservationId);
        var current = await proof.ReadAsync(order.OrderId, Token);
        Assert.Equal(6, current.Version);
        Assert.Equal(StockReservationOrderStatus.NeedsAttention, current.Status);
        Assert.Equal(attempts[0], await RetryAsync(proof, order.OrderId, operationId));
        Assert.Equal(current, await proof.ReadAsync(order.OrderId, Token));
        await AssertCountsAsync(proof, receipts: 1, requests: 4);

        await Assert.ThrowsAsync<CommandReceiptConflictException>(() =>
            RetryAsync(proof, Guid.NewGuid(), operationId)
        );
        var newDecision = await RetryAsync(proof, order.OrderId, Guid.NewGuid());
        Assert.Equal(7, newDecision.Version);
        await AssertCountsAsync(proof, receipts: 2, requests: 5);
    }

    [Fact]
    public async Task FailedCommitRollsBackTheSignalReceiptAndOutgoingRequestTogether()
    {
        var failure = new RejectCommit();
        await using var proof = await LocalWorkflowProof.CreateAsync(
            postgres,
            Token,
            salesInterceptor: failure
        );
        var order = await PauseAsync(proof);
        Guid operationId = Guid.NewGuid();
        failure.Enabled = true;
        await Assert.ThrowsAsync<IOException>(() => RetryAsync(proof, order.OrderId, operationId));
        failure.Enabled = false;
        Assert.Equal(4, (await proof.ReadAsync(order.OrderId, Token)).Version);
        await AssertCountsAsync(proof, receipts: 0, requests: 3);
        Assert.Equal(5, (await RetryAsync(proof, order.OrderId, operationId)).Version);
        await AssertCountsAsync(proof, receipts: 1, requests: 4);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("\"UnknownStatus\"")]
    public async Task InvalidPersistedResultStatusCannotBeReturnedAsAnAcceptedRetry(string status)
    {
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, Token);
        var order = await PauseAsync(proof);
        Guid operationId = Guid.NewGuid();
        await RetryAsync(proof, order.OrderId, operationId);
        // Deliberately corrupt a retained field as a migration owner; runtime writers use typed values.
        await LocalWorkflowProof.SqlAsync(
            proof.Sales,
            "UPDATE sales.command_receipts SET result = jsonb_set(result::jsonb, '{Status}', '"
                + status
                + "'::jsonb)::text",
            Token
        );
        await Assert.ThrowsAsync<JsonException>(() =>
            RetryAsync(proof, order.OrderId, operationId)
        );
        Assert.Equal(5, (await proof.ReadAsync(order.OrderId, Token)).Version);
        await AssertCountsAsync(proof, receipts: 1, requests: 4);
    }

    // The real reservation-order operator commands of each transport (start, retry and read) and
    // the broker's stock-issue start and read, on the worker's restricted Sales login, over
    // worker-only Sales storage and over storage where the HTTP or reply policies are applied.
    [Theory]
    [InlineData("local", "none")]
    [InlineData("local", "http")]
    [InlineData("local", "reply")]
    [InlineData("broker", "none")]
    [InlineData("broker", "http")]
    [InlineData("broker", "reply")]
    public async Task OperatorCommandsRunOnTheWorkerLoginUnderEachSalesPolicySet(
        string transport,
        string policies
    )
    {
        await using var proof = await LocalWorkflowProof.CreateAsync(postgres, Token);
        if (policies == "http")
            await SalesRowSecurityPolicies.ApplyHttpAsync(proof.Sales, Token);
        else if (policies == "reply")
            await SalesRowSecurityPolicies.ApplyReplyAsync(proof.Sales, Token);

        bool local = transport == "local";
        var order = await PauseAsync(proof, async request =>
        {
            await OperatorAsync(
                proof,
                transport,
                local ? "start" : "reserve-order",
                "--OrderId",
                request.OrderId.ToString("D"),
                "--FirstStockId",
                request.First.StockPositionId.ToString("D"),
                "--FirstVersion",
                "2",
                "--FirstQuantity",
                "2",
                "--SecondStockId",
                request.Second.StockPositionId.ToString("D"),
                "--SecondVersion",
                "2",
                "--SecondQuantity",
                "2"
            );
            return await proof.ReadAsync(request.OrderId, Token);
        });
        Assert.Equal(StockReservationOrderStatus.NeedsAttention, order.Status);

        await OperatorAsync(
            proof,
            transport,
            "retry-compensation",
            "--OrderId",
            order.OrderId.ToString("D"),
            "--OperationId",
            Guid.NewGuid().ToString("D")
        );
        Assert.Equal(
            StockReservationOrderStatus.Releasing,
            (await proof.ReadAsync(order.OrderId, Token)).Status
        );
        await AssertCountsAsync(proof, receipts: 1, requests: 4);
        string orderOutput = await OperatorAsync(
            proof,
            transport,
            local ? "read" : "read-order",
            "--OrderId",
            order.OrderId.ToString("D")
        );
        Assert.Equal(
            order.OrderId,
            JsonSerializer
                .Deserialize<JsonElement>(orderOutput)
                .GetProperty(nameof(StockReservationOrder.OrderId))
                .GetGuid()
        );
        if (local)
            return;

        // The broker's stock-issue request commands share the operator registration.
        Guid requestId = Guid.NewGuid();
        await OperatorAsync(
            proof,
            transport,
            "start",
            "--RequestId",
            requestId.ToString("D"),
            "--StockId",
            Guid.NewGuid().ToString("D"),
            "--ReplyDeadline",
            DateTimeOffset.UtcNow.AddMinutes(5).ToString("O", CultureInfo.InvariantCulture)
        );
        string requestOutput = await OperatorAsync(
            proof,
            transport,
            "read",
            "--RequestId",
            requestId.ToString("D")
        );
        Assert.Equal(
            requestId,
            JsonSerializer
                .Deserialize<JsonElement>(requestOutput)
                .GetProperty(nameof(StockIssueRequest.RequestId))
                .GetGuid()
        );
        await AssertCountsAsync(proof, receipts: 1, requests: 5);
    }

    private static async Task<string> OperatorAsync(
        LocalWorkflowProof proof,
        string transport,
        string role,
        params string[] arguments
    )
    {
        var environment = proof.Environment;
        environment["Transport"] = transport;
        await using var child = new ChildHost(
            typeof(Gloaming.Samples.Wholesale.Worker.WorkerLogins).Assembly,
            environment,
            ["--role", role, .. arguments]
        );
        Assert.True(await child.WaitForExitAsync(Token) == 0, child.Output);
        return child.StandardOutput;
    }

    private static async Task<StockReservationOrder> PauseAsync(
        LocalWorkflowProof proof,
        Func<StartStockReservationOrder, Task<StockReservationOrder>>? start = null
    )
    {
        var request = LocalWorkflowProof.Request(Guid.NewGuid(), Guid.NewGuid());
        var order = await (start ?? (started => proof.StartAsync(started, Token)))(request);
        // Deliberately admitted business outcomes, rather than a second Inventory/broker proof.
        await ReplyAsync(
            proof,
            order.OrderId,
            "inventory.reservation-decided",
            new StockReservationDecidedV1(
                order.FirstReservationId,
                request.First.StockPositionId,
                request.First.ExpectedVersion,
                request.First.Quantity,
                StockReservationDecision.Reserved
            )
        );
        await ReplyAsync(
            proof,
            order.OrderId,
            "inventory.reservation-decided",
            new StockReservationDecidedV1(
                order.SecondReservationId,
                request.Second.StockPositionId,
                request.Second.ExpectedVersion,
                request.Second.Quantity,
                StockReservationDecision.InsufficientStock
            )
        );
        await RefuseReleaseAsync(proof, order.OrderId, order.FirstReservationId);
        return await proof.ReadAsync(order.OrderId, Token);
    }

    private static Task RefuseReleaseAsync(
        LocalWorkflowProof proof,
        Guid order,
        Guid reservation
    ) =>
        ReplyAsync(
            proof,
            order,
            "inventory.reservation-released",
            new StockReservationReleasedV1(
                reservation,
                StockReservationReleaseDecision.ReservationNotFound
            )
        );

    private static async Task ReplyAsync<T>(
        LocalWorkflowProof proof,
        Guid order,
        string name,
        T payload
    )
    {
        await using var scope = proof.Scope();
        var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var runner = scope.ServiceProvider.GetRequiredService<
            IWorkflow<StartStockReservationOrder, ReservationState>
        >();
        var key = new WorkflowKey(order, LocalWorkflowProof.Alpha);
        var current = (await runner.ReadAsync(key, Token))!;
        await runner.HandleReplyAsync(
            key,
            new IncomingMessage(
                Guid.NewGuid(),
                "inventory",
                name,
                1,
                JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web),
                LocalWorkflowProof.Alpha,
                order.ToString("D"),
                current.PendingCommandId!.Value.ToString("D")
            ),
            Token
        );
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private static async Task<StockReservationOrder> RetryAsync(
        LocalWorkflowProof proof,
        Guid order,
        Guid operationId
    )
    {
        await using var scope = proof.Scope(actor: true);
        return await scope
            .ServiceProvider.GetRequiredService<IStockReservationOrders>()
            .RetryCompensationAsync(order, operationId, Token);
    }

    private static async Task AssertCountsAsync(
        LocalWorkflowProof proof,
        int receipts,
        int requests
    )
    {
        Assert.Equal(
            receipts,
            await LocalWorkflowProof.CountAsync(
                proof.Sales,
                "SELECT count(*) FROM sales.command_receipts",
                Token
            )
        );
        Assert.Equal(
            requests,
            await LocalWorkflowProof.CountAsync(
                proof.Sales,
                "SELECT count(*) FROM sales.outbox_messages",
                Token
            )
        );
    }

    private sealed class RejectCommit : DbTransactionInterceptor
    {
        internal bool Enabled { get; set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        ) =>
            Enabled
                ? throw new IOException("The signal attempt cannot commit.")
                : ValueTask.FromResult(result);
    }
}
