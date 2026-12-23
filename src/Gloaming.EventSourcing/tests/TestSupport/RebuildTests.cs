using System.Text.Json;
using Gloaming.Events.History;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

public abstract class RebuildTests(TestDatabase provider)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PooledContext_ReusedAfterARebuild_CommitsTheNextRebuildOrAppend(
        bool rebuildAgain
    )
    {
        var (connection, id) = await SeedAsync(provider);
        var services = new ServiceCollection();
        services.AddDbContextPool<LedgerDatabase>(
            options => options.UseLedger(provider, connection),
            poolSize: 1
        );
        await using var container = services.BuildServiceProvider();
        LedgerDatabase previous;
        await using (var first = container.CreateAsyncScope())
        {
            previous = first.ServiceProvider.GetRequiredService<LedgerDatabase>();
            await using var transaction = await previous.Database.BeginTransactionAsync(Token);
            await new LedgerRebuilder(previous).RebuildAsync(id, Token);
            await transaction.CommitAsync(Token);
        }

        await using (var next = container.CreateAsyncScope())
        {
            var database = next.ServiceProvider.GetRequiredService<LedgerDatabase>();
            Assert.Same(previous, database);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            if (rebuildAgain)
                await new LedgerRebuilder(database).RebuildAsync(id, Token);
            else
            {
                var store = new LedgerStore(database);
                var aggregate = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
                aggregate.Move(1);
                await store.AppendAsync(aggregate, Token);
            }

            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertCommittedAsync(
            provider,
            connection,
            id,
            rebuildAgain ? 15 : 16,
            rebuildAgain ? 2 : 3
        );
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("behind")]
    [InlineData("corrupt")]
    [InlineData("correct")]
    public async Task InlineState_MissingBehindCorruptOrCurrent_IsRebuiltWithoutChangingHistory(
        string damage
    )
    {
        var (connection, id) = await SeedAsync(provider);
        if (damage == "missing")
            await ExecuteAsync(provider, connection, DeleteStateSql(provider));

        if (damage == "behind")
            await ExecuteAsync(
                provider,
                connection,
                SetStateVersionSql(provider, 1),
                SetStateSql(provider, """{"Amount":99}""")
            );
        if (damage == "corrupt")
            await ExecuteAsync(provider, connection, SetStateSql(provider, "[]"));

        await using (var database = Open(provider, connection))
        {
            var before = await database
                .Set<StoredEventRecord>()
                .AsNoTracking()
                .OrderBy(row => row.StreamVersion)
                .ToArrayAsync(Token);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var result = await new LedgerRebuilder(database).RebuildAsync(id, Token);
            Assert.Equal(2, result!.Version);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
            var after = await database
                .Set<StoredEventRecord>()
                .AsNoTracking()
                .OrderBy(row => row.StreamVersion)
                .ToArrayAsync(Token);
            Assert.Equal(
                before.Select(row =>
                    (row.EventId, row.StreamVersion, row.RecordedAt, row.Payload.GetRawText())
                ),
                after.Select(row =>
                    (row.EventId, row.StreamVersion, row.RecordedAt, row.Payload.GetRawText())
                )
            );
        }

        await AssertCommittedAsync(provider, connection, id);
        await using (var database = Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(database);
            var aggregate = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            Assert.Throws<InvalidOperationException>(() => aggregate.Move(-16));
            Assert.Empty(aggregate.PendingEvents);
            aggregate.Move(-14);
            await store.AppendAsync(aggregate, Token);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertCommittedAsync(provider, connection, id, 1, 3);
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("order")]
    [InlineData("duplicate")]
    [InlineData("regression")]
    [InlineData("tail")]
    [InlineData("extra")]
    [InlineData("time")]
    [InlineData("offset")]
    [InlineData("identity")]
    [InlineData("version")]
    [InlineData("null")]
    [InlineData("pending")]
    public async Task InvalidReplay_FromAFaultyReaderOrRehydrate_IsRejectedWithoutTracking(
        string fault
    )
    {
        var (connection, id) = await SeedAsync(provider);
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var action = () => new LedgerRebuilder(database, fault).RebuildAsync(id, Token);
        if (fault == "null")
            await Assert.ThrowsAsync<ArgumentNullException>(action);
        else if (fault is "gap" or "order" or "duplicate" or "regression" or "tail" or "extra")
        {
            var exception = await Assert.ThrowsAsync<EventHistoryException>(action);
            Assert.Equal(
                fault switch
                {
                    "regression" => EventHistoryFailure.RecordedTimeRegression,
                    "tail" or "extra" => EventHistoryFailure.RangeMismatch,
                    _ => EventHistoryFailure.UnexpectedVersion,
                },
                exception.Reason
            );
        }
        else
            await Assert.ThrowsAsync<InvalidDataException>(action);
        Assert.Empty(database.ChangeTracker.Entries());
        await transaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("position")]
    [InlineData("endpoint")]
    [InlineData("ahead")]
    [InlineData("candidate")]
    public async Task CorruptStoredDataOrInvalidCandidate_OnRebuild_IsRejectedWithoutTrackingOrSaving(
        string fault
    )
    {
        var (connection, id) = await SeedAsync(provider);
        string events = LedgerTable(provider, "events");
        string streams = LedgerTable(provider, "event_streams");
        // A state a rebuild would change, so that a saved repair shows.
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        if (fault == "schema")
            await ExecuteAsync(
                provider,
                connection,
                $"UPDATE {events} SET schema_version = 2 WHERE stream_version = 1"
            );
        if (fault == "position")
            await ExecuteAsync(
                provider,
                connection,
                $"DELETE FROM {events} WHERE stream_version = 1"
            );

        if (fault == "endpoint")
            await ExecuteAsync(
                provider,
                connection,
                $"UPDATE {streams} SET created_at = {provider.AddSecondsSql("created_at", -1)}"
            );
        if (fault == "ahead")
            await ExecuteAsync(provider, connection, SetStateVersionSql(provider, 3));

        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var stored = await StoredAsync();
        if (fault == "candidate")
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new LedgerRebuilder(database, failCandidate: true).RebuildAsync(id, Token)
            );
        else if (fault == "position")
            await Assert.ThrowsAsync<EventHistoryException>(() =>
                new LedgerRebuilder(database).RebuildAsync(id, Token)
            );
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new LedgerRebuilder(database).RebuildAsync(id, Token)
            );
        Assert.Empty(database.ChangeTracker.Entries());
        Assert.Equal(stored, await StoredAsync());

        // What a rebuild writes: the header's stamp and the state row, read in the transaction.
        async Task<(Guid Stamp, long Version, DateTimeOffset RecordedAt, int Amount)> StoredAsync()
        {
            var header = await database.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
            var row = await database.Set<BalanceRow>().AsNoTracking().SingleAsync(Token);
            int amount = row.State.Deserialize<Balance>()!.Amount;
            return (header.ConcurrencyStamp, row.Version, row.RecordedAt, amount);
        }
    }

    [Fact]
    public async Task FailedRebuild_OnceRolledBack_LeavesTheStateUnchangedForAFreshRebuild()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(
            provider,
            connection,
            SetStateSql(provider, """{"Amount":99}"""),
            provider.AddCheckSql("ledger", "balances", "reject_repair", row =>
                $"{provider.JsonIntegerSql(row + provider.Quote("State"), "Amount")} <> 15"
            )
        );
        await using (var database = Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await Assert.ThrowsAsync<DbUpdateException>(() =>
                new LedgerRebuilder(database).RebuildAsync(id, Token)
            );
            await transaction.RollbackAsync(Token);
        }

        await using (var read = Open(provider, connection))
        {
            Assert.Equal(
                99,
                (await read.Set<BalanceRow>().SingleAsync(Token))
                    .State.Deserialize<Balance>()!
                    .Amount
            );
        }

        await ExecuteAsync(
            provider,
            connection,
            provider.DropCheckSql("ledger", "balances", "reject_repair")
        );
        await using (var database = Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await new LedgerRebuilder(database).RebuildAsync(id, Token);
            await transaction.RollbackAsync(Token);
        }

        await using (var database = Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            await new LedgerRebuilder(database).RebuildAsync(id, Token);
            await transaction.CommitAsync(Token);
        }

        await AssertCommittedAsync(provider, connection, id);
    }
}
