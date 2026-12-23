using Gloaming.EventReactions;
using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.IntegrationTests.Api;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

// Composes: EventReactions with the EntityFrameworkCore save coordinator, Tenancy and
// Persistence RLS.
// Protects: required allowance reservation.
public sealed partial class ReactionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    internal static Guid First { get; } = Guid.Parse("d2100000-0000-0000-0000-000000000001");
    private static Guid Second { get; } = Guid.Parse("d2100000-0000-0000-0000-000000000002");

    private static SalesDbContext Db(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<SalesDbContext>();

    private static EventReactionDispatcher<SalesModule> Events(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<EventReactionDispatcher<SalesModule>>();

    private static DraftOrderStaging Commands(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<DraftOrderStaging>();

    // The sample's reaction handles a synchronous save in a method of its own.
    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task AllSaveOverloadsCommitSubmissionAndReactionTogetherWithoutRepeating(
        string save
    )
    {
        var logins = await SetupAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var scope = SalesComposition.CreateScope(provider);
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(scope).SubmitAsync(new(First, 1), Token)
        );
        Assert.Equal(1, Events(scope).PendingCount);
        if (save == "sync")
            database.SaveChanges();
        else
            await database.SaveChangesAsync(Token);

        Assert.Equal(0, Events(scope).PendingCount);
        await AssertStateAsync(logins, First, false, 0, 1);
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        await transaction.CommitAsync(Token);
        await AssertStateAsync(logins, First, true, 40, 2);
    }

    [Fact]
    public async Task LaterRequiredRejectionDiscardsTheWholeBatchAndRequiresFreshRecovery()
    {
        var logins = await SetupAsync(secondAmount: 70);
        await using var provider = SalesComposition.CreateProvider(logins);
        await using (var scope = SalesComposition.CreateScope(provider))
        {
            var database = Db(scope);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.IsType<DraftOrderChangeResult.Changed>(
                await Commands(scope).SubmitAsync(new(First, 1), Token)
            );
            Assert.IsType<DraftOrderChangeResult.Changed>(
                await Commands(scope).SubmitAsync(new(Second, 1), Token)
            );
            var failure = await Assert.ThrowsAsync<OrderAllowanceExceededException>(() =>
                database.SaveChangesAsync(Token)
            );
            Assert.Equal(110, failure.Requested);
            Assert.Equal(0, Events(scope).PendingCount);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.SaveChangesAsync(Token)
            );
            await transaction.RollbackAsync(CancellationToken.None);
        }

        await AssertStateAsync(logins, First, false, 0, 1);
        await AssertStateAsync(logins, Second, false, 0, 1);
        await SubmitAndCommitAsync(provider, First);
        await AssertStateAsync(logins, First, true, 40, 2);
    }

    [Fact]
    public async Task ReadsHydrationStaleRequestsAndAlreadySubmittedDecisionsProduceNoFacts()
    {
        var logins = await SetupAsync();
        await using var provider = SalesComposition.CreateProvider(logins);
        await SubmitAndCommitAsync(provider, First);
        await using var scope = SalesComposition.CreateScope(provider);
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.Conflict>(
            await Commands(scope).SubmitAsync(new(First, 1), Token)
        );
        Assert.IsType<DraftOrderChangeResult.AlreadySubmitted>(
            await Commands(scope).SubmitAsync(new(First, 2), Token)
        );
        Assert.IsType<DraftOrderChangeResult.NotFound>(
            await Commands(scope).SubmitAsync(new(Guid.NewGuid(), 1), Token)
        );
        Assert.IsType<DraftOrderChangeResult.AlreadySubmitted>(
            await Commands(scope)
                .ChangeLinesAsync(
                    new(First, 2, [new DraftOrderLineChange.Change(SalesStaging.LineId, 1, 20)]),
                    Token
                )
        );
        _ = Assert
            .Single(database.ChangeTracker.Entries<Sales.DraftOrders.DraftOrderRow>())
            .Entity.ToAggregate();
        Assert.Equal(0, Events(scope).PendingCount);
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        await transaction.CommitAsync(Token);
        await AssertStateAsync(logins, First, true, 40, 2);
    }

    [Fact]
    public async Task MissingAllowanceFailsRequiredHandlingInsteadOfSilentlySkippingIt()
    {
        var logins = await SetupAsync(openAllowance: false);
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var scope = SalesComposition.CreateScope(provider);
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(scope).SubmitAsync(new(First, 1), Token)
        );
        var failure = await Assert.ThrowsAsync<OrderAllowanceUnavailableException>(() =>
            database.SaveChangesAsync(Token)
        );
        Assert.Equal("EUR", failure.Currency);
        Assert.Equal(0, Events(scope).PendingCount);
        await transaction.RollbackAsync(CancellationToken.None);
        await using var read = SalesComposition.CreateScope(provider);
        Assert.False(
            (
                await read
                    .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                    .ReadAsync(First, Token)
            )!.IsSubmitted
        );
    }

    private async Task<ApiHostLogins> SetupAsync(
        decimal firstAmount = 40,
        decimal? secondAmount = null,
        bool openAllowance = true,
        decimal ceiling = 100
    )
    {
        var logins = await SalesComposition.SetupAsync(postgres, Token);
        await using var owner = SalesComposition.OwnerContext(logins.Owner);
        if (openAllowance)
            SalesDemoSeed.StageOrderAllowance(owner, ceiling);

        owner.StageDraft(SalesStaging.Draft(First, firstAmount));
        if (secondAmount is not null)
            owner.StageDraft(SalesStaging.Draft(Second, secondAmount.Value));

        await owner.SaveChangesAsync(Token);
        return logins;
    }

    private static async Task SubmitAndCommitAsync(ServiceProvider provider, Guid id)
    {
        await using var scope = SalesComposition.CreateScope(provider);
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(scope).SubmitAsync(new(id, 1), Token)
        );
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private static async Task AssertStateAsync(
        ApiHostLogins logins,
        Guid id,
        bool submitted,
        decimal reserved,
        long version
    )
    {
        await using var provider = SalesComposition.CreateProvider(logins);
        await using var read = SalesComposition.CreateScope(provider);
        var order = await read
            .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
            .ReadAsync(id, Token);
        Assert.NotNull(order);
        Assert.Equal(submitted, order.IsSubmitted);
        Assert.Equal(submitted ? 2 : 1, order.Version);
        await using var owner = SalesComposition.OwnerContext(logins.Owner);
        var allowance = await owner.OrderAllowances.AsNoTracking().SingleAsync(Token);
        Assert.Equal(reserved, allowance.Reserved);
        Assert.Equal(version, allowance.Version);
    }
}
