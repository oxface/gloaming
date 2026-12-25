using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// Derived where the EF provider names the row whose insert failed: PostgreSQL and SQLite.
public abstract class MixedSaveUniqueViolationBehaviour(TestDatabase provider)
{
    [Fact]
    public async Task UniqueViolation_OfANonStreamRowInAStreamSave_IsNotAStreamConflict()
    {
        var (connection, id) = await SeedAsync(provider);
        await using (var seed = Open(provider, connection))
        {
            seed.Add(new LedgerLabel { Name = "taken" });
            await seed.SaveChangesAsync(Token);
        }

        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        database.Add(new LedgerLabel { Name = "taken" });
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            database.SaveChangesAsync(Token)
        );
        Assert.True(
            provider.IsUniqueViolation(Assert.IsAssignableFrom<DbException>(failure.InnerException))
        );
        Assert.Contains(failure.Entries, entry => entry.Entity is LedgerLabel);
        Assert.False(EventStreamConflicts.IsStreamConflict(failure));
        Assert.False(
            EventStreamConflicts.IsStreamConflict(failure, new DatabaseUniqueViolations(provider))
        );
    }
}
