using System.Text.Json;
using Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Local;
using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.DomainEvents;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

// Composes: CommandReceipts and EventReactions in one Sales transaction, with Tenancy ownership.
// Protects: draft submission permissions and stored results.
public sealed partial class ReactionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentReceiptAttemptsWaitForTheOwnerThenReplayOrRejectChangedInput(
        bool differentInput
    )
    {
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        Guid operationId = Guid.NewGuid();
        await using var first = DomainEventComposition.CreateScope(provider);
        await using var transaction = await Db(first).Database.BeginTransactionAsync(Token);
        var accepted = Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(first).SubmitAsync(new(First, 1, operationId), Token)
        );
        var competing = SubmitReceiptedAsync(
            provider,
            new(First, differentInput ? 2 : 1, operationId)
        );
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await LocalWorkflowProof.EventuallyAsync(
            async () =>
                competing.IsCompleted
                || await LocalWorkflowProof.CountAsync(
                    connection,
                    "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())",
                    deadline.Token
                ) == 1,
            deadline.Token
        );
        Assert.False(competing.IsCompleted);
        await Db(first).SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        if (differentInput)
            await Assert.ThrowsAsync<CommandReceiptConflictException>(() => competing);
        else
            Assert.Equal(
                JsonSerializer.Serialize(accepted.Proposed),
                JsonSerializer.Serialize((await competing).Proposed)
            );

        await AssertStateAsync(provider, First, true, 40, 2);
        Assert.Equal(1, await ReceiptCountAsync(connection));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbruptProcessDeathReleasesTheLockAndRecoversTheCommittedOrRolledBackAttempt(
        bool committed
    )
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await SetupAsync();
        Guid operationId = Guid.NewGuid();
        var request = new SubmitDraftOrder(First, 1, operationId);
        await using (
            var child = new ChildHost(
                typeof(ReactionTests).Assembly,
                new()
                {
                    ["WHOLESALE_SCENARIO_CONNECTION"] = connection,
                    ["WHOLESALE_RECEIPT_OPERATION_ID"] = operationId.ToString("D"),
                },
                "--scenario",
                committed ? "receipt-after-commit" : "receipt-before-commit"
            )
        )
        {
            await child.WaitForOutputAsync("receipt-cut-ready", token);
            Assert.Equal(committed ? 1 : 0, await ReceiptCountAsync(connection));
            await child.KillAsync(token);
        }

        await using var provider = Provider(connection);
        Assert.Equal(committed ? 1 : 0, await ReceiptCountAsync(connection));
        await AssertStateAsync(provider, First, committed, committed ? 40 : 0, committed ? 2 : 1);

        var recovered = await SubmitReceiptedAsync(provider, request);
        Assert.True(recovered.Proposed.IsSubmitted);
        Assert.Equal(2, recovered.Proposed.Version);
        var replay = await SubmitReceiptedAsync(provider, request);
        Assert.Equal(
            JsonSerializer.Serialize(recovered.Proposed),
            JsonSerializer.Serialize(replay.Proposed)
        );
        Assert.Equal(1, await ReceiptCountAsync(connection));
        await AssertStateAsync(provider, First, true, 40, 2);
    }

    [Fact]
    public async Task FailedRequiredReactionDoesNotRetainAnAcceptedCommandResult()
    {
        string connection = await SetupAsync(ceiling: 20);
        await using var provider = Provider(connection);
        var request = new SubmitDraftOrder(First, 1, Guid.NewGuid());
        await Assert.ThrowsAsync<OrderAllowanceExceededException>(() =>
            SubmitReceiptedAsync(provider, request)
        );
        Assert.Equal(0, await ReceiptCountAsync(connection));
        await AssertStateAsync(provider, First, false, 0, 1);
        await LocalWorkflowProof.SqlAsync(
            connection,
            "UPDATE sales.customer_order_allowances SET ceiling = 100",
            Token
        );
        await SubmitReceiptedAsync(provider, request);
        await AssertStateAsync(provider, First, true, 40, 2);
    }

    [Fact]
    public async Task ReplayingAReceiptStillRequiresCurrentResourcePermission()
    {
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        var request = new SubmitDraftOrder(First, 1, Guid.NewGuid());
        await SubmitReceiptedAsync(provider, request);
        await LocalWorkflowProof.SqlAsync(
            connection,
            "DELETE FROM sales.draft_order_grants",
            Token
        );
        await using var denied = DomainEventComposition.CreateScope(provider);
        await using var transaction = await Db(denied).Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.NotFound>(
            await Commands(denied).SubmitAsync(request, Token)
        );
        Assert.Equal(1, await ReceiptCountAsync(connection));
    }

    [Fact]
    public async Task TheSameOperationIdentityCanBelongToIndependentOrganizations()
    {
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        Guid operationId = Guid.NewGuid();
        await SubmitReceiptedAsync(provider, new(First, 1, operationId));
        await using (var beta = DomainEventComposition.CreateScope(provider, "wholesale-beta"))
        {
            SalesDemoSeed.Stage(Db(beta));
            await Db(beta).SaveChangesAsync(Token);
            var inventory = beta.ServiceProvider.GetRequiredService<InventoryDbContext>();
            InventoryDemoSeed.Stage(inventory, 42);
            await inventory.SaveChangesAsync(Token);
            await using var transaction = await Db(beta).Database.BeginTransactionAsync(Token);
            await beta
                .ServiceProvider.GetRequiredService<ICustomerOrderAllowances>()
                .OpenAsync(SalesDemoSeed.BetaCustomerId, "EUR", 100, Token);
            Assert.IsType<DraftOrderChangeResult.Changed>(
                await Commands(beta)
                    .CreateAsync(
                        DomainEventJourney.Request(First, 30) with
                        {
                            CustomerId = SalesDemoSeed.BetaCustomerId,
                        },
                        Token
                    )
            );
            await Db(beta).SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var beta = DomainEventComposition.CreateScope(provider, "wholesale-beta"))
        {
            await using var transaction = await Db(beta).Database.BeginTransactionAsync(Token);
            var result = Assert.IsType<DraftOrderChangeResult.Changed>(
                await Commands(beta).SubmitAsync(new(First, 1, operationId), Token)
            );
            Assert.Equal(SalesDemoSeed.BetaCustomerId, result.Proposed.CustomerId);
            Assert.Equal(30, result.Proposed.Total);
            await Db(beta).SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(2, await ReceiptCountAsync(connection));
        await AssertStateAsync(provider, First, true, 40, 2);
    }

    [Theory]
    [InlineData("format_version = 2", false)]
    [InlineData("result = '{}'", true)]
    public async Task IncompatibleReceiptReadersFailWithoutRepeatingBusinessWork(
        string corruption,
        bool jsonFailure
    )
    {
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        var request = new SubmitDraftOrder(First, 1, Guid.NewGuid());
        await SubmitReceiptedAsync(provider, request);
        await LocalWorkflowProof.SqlAsync(
            connection,
            "UPDATE sales.command_receipts SET " + corruption,
            Token
        );
        if (jsonFailure)
            await Assert.ThrowsAsync<JsonException>(() => SubmitReceiptedAsync(provider, request));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SubmitReceiptedAsync(provider, request)
            );

        await AssertStateAsync(provider, First, true, 40, 2);
    }

    private static async Task<DraftOrderChangeResult.Changed> SubmitReceiptedAsync(
        ServiceProvider provider,
        SubmitDraftOrder request
    )
    {
        await using var attempt = DomainEventComposition.CreateScope(provider);
        await using var transaction = await Db(attempt).Database.BeginTransactionAsync(Token);
        var result = Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(attempt).SubmitAsync(request, Token)
        );
        await Db(attempt).SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return result;
    }

    private static Task<long> ReceiptCountAsync(string connection) =>
        LocalWorkflowProof.CountAsync(
            connection,
            "SELECT count(*) FROM sales.command_receipts",
            Token
        );
}
