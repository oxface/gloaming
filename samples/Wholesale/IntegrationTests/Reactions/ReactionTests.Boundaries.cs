using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.DomainEvents;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Sales.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Reactions;

// Composes: EventReactions with Tenancy ownership validation.
// Protects: the limits of reaction coverage and allowance ownership.
public sealed partial class ReactionTests
{
    [Theory]
    [InlineData("sync")]
    [InlineData("async")]
    public async Task DirectTrackedSubmissionDoesNotInventADomainFact(string save)
    {
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        await using var scope = DomainEventComposition.CreateScope(provider);
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var root = await database
            .DraftOrders.Include(row => row.Lines)
            .SingleAsync(row => row.Id == First, Token);
        root.IsSubmitted = true;
        root.Version++;
        await SaveAsync(database, save);
        await transaction.CommitAsync(Token);
        await AssertStateAsync(provider, First, true, 0, 1);
    }

    [Theory]
    [InlineData("bulk")]
    [InlineData("sql")]
    [InlineData("provider")]
    public async Task DirectWritesAreCounterexamplesToUniversalDomainEventCoverage(string path)
    {
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        await using (var scope = DomainEventComposition.CreateScope(provider))
        {
            var database = Db(scope);
            if (path == "bulk")
                await database
                    .DraftOrders.Where(row => row.Id == First)
                    .ExecuteUpdateAsync(
                        set =>
                            set.SetProperty(row => row.IsSubmitted, true)
                                .SetProperty(row => row.Version, row => row.Version + 1),
                        Token
                    );
            else if (path == "sql")
                await database.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE sales.draft_orders SET is_submitted = TRUE, version = version + 1 WHERE id = {First}",
                    Token
                );
            else
                await ExecuteAsync(
                    connection,
                    $"UPDATE sales.draft_orders SET is_submitted = TRUE, version = version + 1 WHERE id = '{First:D}'"
                );

            Assert.Empty(database.ChangeTracker.Entries());
            Assert.Equal(0, Events(scope).PendingCount);
            Assert.Equal(0, await database.SaveChangesAsync(Token));
        }

        // These writes deliberately leave a submitted order without its required reservation.
        await AssertStateAsync(provider, First, true, 0, 1);
    }

    [Fact]
    public async Task AnotherOrganizationCannotLoadTheProducerOrReserveItsAllowance()
    {
        string connection = await SetupAsync();
        await using var provider = Provider(connection);
        await using var scope = DomainEventComposition.CreateScope(provider, "wholesale-beta");
        var database = Db(scope);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.IsType<DraftOrderChangeResult.NotFound>(
            await Commands(scope).SubmitAsync(new(First, 1), Token)
        );
        Assert.Null(
            await scope
                .ServiceProvider.GetRequiredService<ICustomerOrderAllowances>()
                .ReadAsync(SalesDemoSeed.AlphaCustomerId, "EUR", Token)
        );
        Assert.Equal(0, await database.SaveChangesAsync(Token));
        await transaction.CommitAsync(Token);
        await AssertStateAsync(provider, First, false, 0, 1);
    }
}
