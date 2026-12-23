using Gloaming.Samples.Wholesale.IntegrationTests.Scenarios.EventPersistence;
using Microsoft.EntityFrameworkCore;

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
}
