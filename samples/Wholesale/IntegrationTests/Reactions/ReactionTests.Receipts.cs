using System.Text.Json;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

// Composes: CommandReceipts and EventReactions in one Sales transaction, with Tenancy ownership
// and Persistence RLS.
// Protects: draft submission permissions and stored results.
public sealed partial class ReactionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentSubmission_UnderOneOperationId_WaitsAndReplaysOnlyTheSameInput(
        bool differentInput
    )
    {
        var logins = await SetupAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        Guid operationId = Guid.NewGuid();
        await using var first = SalesComposition.CreateScope(provider);
        await using var transaction = await Db(first).Database.BeginTransactionAsync(Token);
        var accepted = Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(first).SubmitAsync(new(First, 1, operationId), Token)
        );
        var competing = SubmitReceiptedAsync(
            provider,
            new(First, differentInput ? 2 : 1, operationId)
        );
        await Wait.UntilBlockedAsync(logins.Owner, 1, Token, "advisory");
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

        await AssertStateAsync(logins, First, true, 40, 2);
        Assert.Equal(1, await ReceiptCountAsync(logins.Owner));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubmittingProcess_KilledBeforeOrAfterItsCommit_ReservesOnceWhenRepeated(
        bool committed
    )
    {
        var token = TestContext.Current.CancellationToken;
        var logins = await SetupAsync();
        Guid operationId = Guid.NewGuid();
        var request = new SubmitDraftOrder(First, 1, operationId);
        await using (
            var child = new ChildHost(
                typeof(ReactionTests).Assembly,
                new()
                {
                    ["ConnectionStrings__Access"] = logins.Access,
                    ["ConnectionStrings__Sales"] = logins.Sales,
                    ["ConnectionStrings__Inventory"] = logins.Inventory,
                    ["WHOLESALE_RECEIPT_OPERATION_ID"] = operationId.ToString("D"),
                },
                "--scenario",
                committed ? "receipt-after-commit" : "receipt-before-commit"
            )
        )
        {
            await child.WaitForOutputAsync("receipt-cut-ready", token);
            Assert.Equal(committed ? 1 : 0, await ReceiptCountAsync(logins.Owner));
            await child.KillAsync(token);
        }

        await using var provider = SalesComposition.CreateProvider(logins);
        Assert.Equal(committed ? 1 : 0, await ReceiptCountAsync(logins.Owner));
        await AssertStateAsync(logins, First, committed, committed ? 40 : 0, committed ? 2 : 1);

        var recovered = await SubmitReceiptedAsync(provider, request);
        Assert.True(recovered.Proposed.IsSubmitted);
        Assert.Equal(2, recovered.Proposed.Version);
        var replay = await SubmitReceiptedAsync(provider, request);
        Assert.Equal(
            JsonSerializer.Serialize(recovered.Proposed),
            JsonSerializer.Serialize(replay.Proposed)
        );
        Assert.Equal(1, await ReceiptCountAsync(logins.Owner));
        await AssertStateAsync(logins, First, true, 40, 2);
    }

    [Fact]
    public async Task Submission_OverTheAllowance_KeepsNoReceiptAndLeavesTheKeyUsable()
    {
        var logins = await SetupAsync(ceiling: 20);
        await using var provider = SalesComposition.CreateProvider(logins);
        var request = new SubmitDraftOrder(First, 1, Guid.NewGuid());
        await Assert.ThrowsAsync<OrderAllowanceExceededException>(() =>
            SubmitReceiptedAsync(provider, request)
        );
        Assert.Equal(0, await ReceiptCountAsync(logins.Owner));
        await AssertStateAsync(logins, First, false, 0, 1);
        await Sql.ExecuteAsync(
            logins.Owner,
            "UPDATE sales.customer_order_allowances SET ceiling = 100",
            Token
        );
        await SubmitReceiptedAsync(provider, request);
        await AssertStateAsync(logins, First, true, 40, 2);
    }

    [Fact]
    public async Task SubmissionReplay_AfterTheGrantIsRevoked_IsNotFound()
    {
        var logins = await SetupAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        var request = new SubmitDraftOrder(First, 1, Guid.NewGuid());
        await SubmitReceiptedAsync(provider, request);
        await Sql.ExecuteAsync(logins.Owner, "DELETE FROM sales.draft_order_grants", Token);
        await using var denied = SalesComposition.CreateScope(provider);
        await using var transaction = await Db(denied).Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.NotFound>(
            await Commands(denied).SubmitAsync(request, Token)
        );
        Assert.Equal(1, await ReceiptCountAsync(logins.Owner));
    }

    [Fact]
    public async Task OperationId_SharedByTwoOrganizations_SubmitsEachOrganizationsOwnDraft()
    {
        var logins = await SetupAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        Guid operationId = Guid.NewGuid();
        await SubmitReceiptedAsync(provider, new(First, 1, operationId));
        await using (var owner = SalesComposition.OwnerContext(logins.Owner, "wholesale-beta"))
        {
            SalesDemoSeed.StageOrderAllowance(owner, 100);
            owner.StageDraft(
                SalesStaging.Draft(First, 30) with
                {
                    CustomerId = SalesDemoSeed.BetaCustomerId,
                }
            );
            await owner.SaveChangesAsync(Token);
        }

        await using (var beta = SalesComposition.CreateScope(provider, "wholesale-beta"))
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

        Assert.Equal(2, await ReceiptCountAsync(logins.Owner));
        await AssertStateAsync(logins, First, true, 40, 2);
    }

    [Theory]
    [InlineData("format_version = 2", false)]
    [InlineData("result = '{}'", true)]
    public async Task StoredReceipt_InAnUnreadableFormatOrResult_FailsTheReplayAndReservesNothingMore(
        string corruption,
        bool jsonFailure
    )
    {
        var logins = await SetupAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        var request = new SubmitDraftOrder(First, 1, Guid.NewGuid());
        await SubmitReceiptedAsync(provider, request);
        await Sql.ExecuteAsync(
            logins.Owner,
            "UPDATE sales.command_receipts SET " + corruption,
            Token
        );
        if (jsonFailure)
            await Assert.ThrowsAsync<JsonException>(() => SubmitReceiptedAsync(provider, request));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SubmitReceiptedAsync(provider, request)
            );

        await AssertStateAsync(logins, First, true, 40, 2);
    }

    private static async Task<DraftOrderChangeResult.Changed> SubmitReceiptedAsync(
        ServiceProvider provider,
        SubmitDraftOrder request
    )
    {
        await using var attempt = SalesComposition.CreateScope(provider);
        await using var transaction = await Db(attempt).Database.BeginTransactionAsync(Token);
        var result = Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(attempt).SubmitAsync(request, Token)
        );
        await Db(attempt).SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return result;
    }

    private static Task<long> ReceiptCountAsync(string owner) =>
        Sql.CountAsync(owner, "SELECT count(*) FROM sales.command_receipts", Token);
}
