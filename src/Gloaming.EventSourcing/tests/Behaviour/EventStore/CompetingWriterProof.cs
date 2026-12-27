using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// What the behaviours of overlapping writers share: a second stream, a staged append and the
// consumer's check of a stream that it only read.
public abstract class CompetingWriterProof(TestDatabase provider)
{
    protected TestDatabase Provider => provider;

    // The consumer's statement: true to the version that was read, it takes a new stamp.
    protected static Task<int> ConfirmReadAsync(LedgerDatabase database, Ledger observed)
    {
        Guid stamp = Guid.NewGuid();
        return database
            .Set<LedgerStream>()
            .Where(row => row.Id == observed.Id && row.Version == observed.Version)
            .ExecuteUpdateAsync(
                update => update.SetProperty(row => row.ConcurrencyStamp, stamp),
                Token
            );
    }

    protected static async Task StageMoveAsync(LedgerStore store, Guid id, int amount)
    {
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(amount);
        await store.AppendAsync(ledger, Token);
    }

    // A second stream, at version 1 with 10.
    protected async Task<Guid> OpenLedgerAsync(string connection)
    {
        Guid id = Guid.NewGuid();
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));
        await store.AppendAsync(Ledger.Create(id), Token);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
        return id;
    }
}
