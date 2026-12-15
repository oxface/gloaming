using System.Text.Json;
using Gloaming.Samples.Wholesale.IntegrationTests.Reservations.Local;
using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.DomainEvents;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

// Composes: CommandReceipts, EventReactions, Tenancy and Persistence RLS.
// Protects: draft submission permissions and stored results.
public sealed partial class ReactionTests
{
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
