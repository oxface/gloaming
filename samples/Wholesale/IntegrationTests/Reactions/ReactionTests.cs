using Gloaming.EventReactions;
using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.IntegrationTests.DraftOrders;
using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.DomainEvents;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Gloaming.Samples.Wholesale.Sales.DraftOrders;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

// Composes: EventReactions with the EntityFrameworkCore save coordinator and Tenancy.
// Protects: required allowance reservation.
public sealed partial class ReactionTests(PostgreSqlFixture postgres)
    : IClassFixture<PostgreSqlFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static Guid First => DomainEventComposition.FirstOrderId;
    private static Guid Second => DomainEventComposition.SecondOrderId;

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
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        await using var scope = DomainEventComposition.CreateScope(provider);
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
        await AssertStateAsync(provider, First, false, 0, 1);
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        await transaction.CommitAsync(Token);
        await AssertStateAsync(provider, First, true, 40, 2);
    }

    [Fact]
    public async Task LaterRequiredRejectionDiscardsTheWholeBatchAndRequiresFreshRecovery()
    {
        string connection = await SetupAsync(secondAmount: 70);
        await using var provider = Provider(connection);
        await using (var scope = DomainEventComposition.CreateScope(provider))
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

        await AssertStateAsync(provider, First, false, 0, 1);
        await AssertStateAsync(provider, Second, false, 0, 1);
        await SubmitAndCommitAsync(provider, First);
        await AssertStateAsync(provider, First, true, 40, 2);
    }

    [Fact]
    public async Task ReadsHydrationStaleRequestsAndAlreadySubmittedDecisionsProduceNoFacts()
    {
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        await SubmitAndCommitAsync(provider, First);
        await using var scope = DomainEventComposition.CreateScope(provider);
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
                    new(
                        First,
                        2,
                        [new DraftOrderLineChange.Change(DomainEventComposition.LineId, 1, 20)]
                    ),
                    Token
                )
        );
        var loaded = Assert
            .Single(database.ChangeTracker.Entries<Sales.DraftOrders.DraftOrderRow>())
            .Entity.ToAggregate();
        Assert.Equal(0, Events(scope).PendingCount);
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        await transaction.CommitAsync(Token);
        await AssertStateAsync(provider, First, true, 40, 2);
    }

    [Fact]
    public async Task MissingAllowanceFailsRequiredHandlingInsteadOfSilentlySkippingIt()
    {
        string connection = await SetupAsync(openAllowance: false);
        await using var provider = Provider(connection);
        await using var scope = DomainEventComposition.CreateScope(provider);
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
        await using var read = DomainEventComposition.CreateScope(provider);
        Assert.False(
            (
                await read
                    .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
                    .ReadAsync(First, Token)
            )!.IsSubmitted
        );
    }

    private static ServiceProvider Provider(string connection, params IInterceptor[] interceptors)
    {
        var services = DomainEventComposition.CreateServices(connection);
        if (interceptors.Length > 0)
            services.AddDbContext<SalesDbContext>(options => options.AddInterceptors(interceptors));

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private async Task<string> SetupAsync(
        decimal firstAmount = 40,
        decimal? secondAmount = null,
        bool openAllowance = true,
        decimal ceiling = 100
    )
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await using var provider = Provider(connection);
        await DomainEventComposition.SetupAsync(provider, Token);
        await using var scope = DomainEventComposition.CreateScope(provider);
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (openAllowance)
            scope.ServiceProvider.StageAllowance(SalesDemoSeed.AlphaCustomerId, ceiling);

        scope.ServiceProvider.StageDraft(DomainEventComposition.Request(First, firstAmount));
        if (secondAmount is not null)
            scope.ServiceProvider.StageDraft(
                DomainEventComposition.Request(Second, secondAmount.Value)
            );

        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return connection;
    }

    private static async Task SubmitAndCommitAsync(ServiceProvider provider, Guid id)
    {
        await using var scope = DomainEventComposition.CreateScope(provider);
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.Changed>(
            await Commands(scope).SubmitAsync(new(id, 1), Token)
        );
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
    }

    private static async Task AssertStateAsync(
        ServiceProvider provider,
        Guid id,
        bool submitted,
        decimal reserved,
        long version
    )
    {
        await using var read = DomainEventComposition.CreateScope(provider);
        var order = await read
            .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
            .ReadAsync(id, Token);
        Assert.NotNull(order);
        Assert.Equal(submitted, order.IsSubmitted);
        Assert.Equal(submitted ? 2 : 1, order.Version);
        var allowance = await read
            .ServiceProvider.GetRequiredService<SalesDbContext>()
            .OrderAllowances.AsNoTracking()
            .SingleAsync(Token);
        Assert.Equal(reserved, allowance.Reserved);
        Assert.Equal(version, allowance.Version);
    }
}
