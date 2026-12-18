using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.EventPersistence;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Wholesale.IntegrationTests.EventPersistence;

// Composes: EventSourcing with the EntityFrameworkCore save coordinator's Tenancy and Auditing
// validators and Messaging.
public sealed partial class AppendTests
{
    [Fact]
    public async Task AlreadyTrackedInlineStateRejectsTheEntireProposalBeforeStaging()
    {
        string connection = await SeedAsync();
        await using var provider = Provider(connection);
        await using (var write = Scope(provider, Alpha))
        {
            var database = Context(write);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var model = database
                .Model.GetEntityTypes()
                .Single(type => type.GetTableName() == ("stock_position_current"));
            var tracked = await database.FindAsync(model.ClrType, [Alpha, Id], Token);
            Assert.NotNull(tracked);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AppendAsync(write, 3, WinningBatch)
            );
            var entry = Assert.Single(database.ChangeTracker.Entries());
            Assert.Same(tracked, entry.Entity);
            Assert.Equal(EntityState.Unchanged, entry.State);
            Assert.Equal(3L, entry.Property("Version").CurrentValue);
            await transaction.RollbackAsync(Token);
        }

        await AssertReadAsync(provider, (3, 5m));
        Assert.Equal(3, await EventCountAsync(connection));
    }

    [Fact]
    public async Task AvailabilityFiltersInlineStateInPostgreSqlWithoutReadingEvents()
    {
        string connection = await SeedAsync();
        var observation = new QueryObservation("inventory");
        await using var provider = Provider(connection, observation);
        await using (var read = Scope(provider, Alpha))
        {
            var queries = read.ServiceProvider.GetRequiredService<IStockPositionQueries>();
            var available = Assert.Single(await queries.ReadAvailableAsync(5, Token));
            Assert.Equal((Id, 3L, 5m), (available.Id, available.Version, available.OnHand));
            Assert.Empty(await queries.ReadAvailableAsync(6, Token));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                queries.ReadAvailableAsync(0, Token)
            );
        }

        await using (var read = Scope(provider, Beta))
            Assert.Empty(
                await read
                    .ServiceProvider.GetRequiredService<IStockPositionQueries>()
                    .ReadAvailableAsync(1, Token)
            );
        Assert.DoesNotContain(observation.Commands, command =>
            command.Sql.Contains("FROM inventory.events", StringComparison.Ordinal)
        );
        Assert.Contains(observation.Commands, command =>
            command.Sql.Contains("onHand", StringComparison.Ordinal)
            && command.Sql.Contains(">=", StringComparison.Ordinal)
        );
    }
}
