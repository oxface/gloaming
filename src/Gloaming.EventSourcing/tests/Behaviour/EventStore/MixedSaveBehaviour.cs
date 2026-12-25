using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// A save that appends events and also writes a row of the consumer's own.
public abstract class MixedSaveBehaviour(TestDatabase provider)
{
    [Fact]
    public async Task ConcurrencyFailure_OfANonStreamRowInAStreamSave_IsNotAStreamConflict()
    {
        var (connection, id) = await SeedAsync(provider);
        await using (var seed = Open(provider, connection))
        {
            seed.Add(new LedgerLabel { Name = "stale" });
            await seed.SaveChangesAsync(Token);
        }

        await using var database = Open(provider, connection);
        var label = await database.Set<LedgerLabel>().SingleAsync(Token);
        await using (var other = Open(provider, connection))
            await other.Set<LedgerLabel>().ExecuteDeleteAsync(Token);

        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        database.Remove(label);
        var failure = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            database.SaveChangesAsync(Token)
        );
        Assert.False(EventStreamConflicts.IsStreamConflict(failure));
        Assert.False(
            EventStreamConflicts.IsStreamConflict(failure, new DatabaseUniqueViolations(provider))
        );
    }
}
