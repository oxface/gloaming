using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

public abstract class ChangeDetectionBehaviour(TestDatabase provider)
{
    // The append and the rebuild detect the stream header they change, so the save writes its new
    // concurrency stamp even when the consumer turned automatic detection off.
    [Theory]
    [InlineData("append", true)]
    [InlineData("append", false)]
    [InlineData("rebuild", true)]
    [InlineData("rebuild", false)]
    public async Task StreamHeader_OnAppendOrRebuild_IsSavedWithOrWithoutAutomaticDetection(
        string save,
        bool autoDetect
    )
    {
        var (connection, id) = await SeedAsync(provider);
        if (save == "rebuild")
            await ExecuteAsync(provider, connection, SetStateSql(provider, "[]"));

        Guid stamp = await StampAsync();
        await using (var database = Open(provider, connection))
        {
            database.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            if (save == "append")
            {
                var store = new LedgerStore(database);
                var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
                ledger.Move(5);
                await store.AppendAsync(ledger, Token);
                await database.SaveChangesAsync(Token);
            }
            else
            {
                await new LedgerRebuilder(database).RebuildAsync(id, Token);
            }

            await transaction.CommitAsync(Token);
        }

        if (save == "append")
            await AssertCommittedAsync(provider, connection, id, 20, 3);
        else
            await AssertCommittedAsync(provider, connection, id);

        Assert.NotEqual(stamp, await StampAsync());

        async Task<Guid> StampAsync()
        {
            await using var observer = Open(provider, connection);
            var header = await observer.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
            return header.ConcurrencyStamp;
        }
    }
}
