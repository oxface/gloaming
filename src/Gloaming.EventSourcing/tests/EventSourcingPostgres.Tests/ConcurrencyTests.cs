using System.Data.Common;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Update;
using Npgsql;
using static Gloaming.EventSourcing.Postgres.Tests.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class ConcurrencyTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task SameVersionRepairInvalidatesAWriterWhichDecidedFromCorruptState()
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(connection, "UPDATE ledger.balances SET \"State\" = '{\"Amount\":99}'");
        var commands = new CommandTrace();
        await using var writer = Open(connection, commands);
        await using var writeTransaction = await writer.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(writer);
        var aggregate = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        aggregate.Move(-90); // Eligible only under the corrupt observed state.
        await store.AppendAsync(aggregate, Token);
        var oldStamp = writer
            .ChangeTracker.Entries<LedgerStream>()
            .Single()
            .Property(row => row.ConcurrencyStamp)
            .OriginalValue;
        await using (var repair = Open(connection))
        {
            await using var transaction = await repair.Database.BeginTransactionAsync(Token);
            await new LedgerRebuilder(repair).RebuildAsync(id, Token);
            await transaction.CommitAsync(Token);
        }
        var failure = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            writer.SaveChangesAsync(Token)
        );
        Assert.Contains(failure.Entries, entry => entry.Entity is LedgerStream);
        string executedSql = string.Join("\n", commands.Commands);
        Assert.Contains("UPDATE ledger.event_streams", executedSql, StringComparison.Ordinal);
        Assert.Contains("AND concurrency_stamp =", executedSql, StringComparison.Ordinal);
        Assert.Contains("AND version =", executedSql, StringComparison.Ordinal);
        await writeTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(connection, id);
        await using var fresh = Open(connection);
        var header = await fresh.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        Assert.NotEqual(oldStamp, header.ConcurrencyStamp);
        await using var freshTransaction = await fresh.Database.BeginTransactionAsync(Token);
        var restored = (
            await new LedgerStore(fresh).GetForWritingAsync(id, cancellationToken: Token)
        )!;
        Assert.Throws<InvalidOperationException>(() => restored.Move(-90));
        Assert.Empty(restored.PendingEvents);
    }

    [Fact]
    public async Task AppendInvalidatesAnEarlierCapturedRepairAndFreshReplayUsesNewHead()
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(connection, "UPDATE ledger.balances SET \"State\" = '{\"Amount\":99}'");
        await using var repair = Open(connection);
        await using var repairTransaction = await repair.Database.BeginTransactionAsync(Token);
        await using (var writer = Open(connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(writer);
            var aggregate = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            aggregate.Move(1);
            await store.AppendAsync(aggregate, Token);
            await writer.SaveChangesAsync(Token);
            // The uncommitted append holds the header row: the repair reads the old head and
            // its save waits on that lock until the append commits.
            var repairing = new LedgerRebuilder(repair).RebuildAsync(id, Token);
            await LockWaitAsync(connection);
            await transaction.CommitAsync(Token);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => repairing);
        }
        await repairTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(connection, id, 100, 3);
        await using var fresh = Open(connection);
        await using var freshTransaction = await fresh.Database.BeginTransactionAsync(Token);
        Assert.Equal(3, (await new LedgerRebuilder(fresh).RebuildAsync(id, Token))!.Version);
        await freshTransaction.CommitAsync(Token);
        await AssertCommittedAsync(connection, id, 16, 3);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("repair")]
    [InlineData("missing")]
    public async Task CompetingRepairsOrWritersHaveOneNativeWinner(string writes)
    {
        var (connection, id) = await SeedAsync(postgres);
        bool rebuilding = writes != "append";
        if (writes == "missing")
            await ExecuteAsync(connection, "TRUNCATE ledger.balances");
        await using var first = Open(connection);
        await using var second = Open(connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        DbUpdateException failure;
        if (rebuilding)
        {
            // Each rebuild saves; the second reads the first's old head, then waits on its lock.
            // With the state missing, both insert it and the second can lose on its key.
            await new LedgerRebuilder(first).RebuildAsync(id, Token);
            var losing = new LedgerRebuilder(second).RebuildAsync(id, Token);
            await LockWaitAsync(connection);
            await firstTransaction.CommitAsync(Token);
            failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() => losing);
        }
        else
        {
            var firstStore = new LedgerStore(first);
            var secondStore = new LedgerStore(second);
            var a = (await firstStore.GetForWritingAsync(id, cancellationToken: Token))!;
            var b = (await secondStore.GetForWritingAsync(id, cancellationToken: Token))!;
            a.Move(1);
            b.Move(2);
            await firstStore.AppendAsync(a, Token);
            await secondStore.AppendAsync(b, Token);
            await first.SaveChangesAsync(Token);
            await firstTransaction.CommitAsync(Token);
            failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
                second.SaveChangesAsync(Token)
            );
        }
        Assert.True(EventStreamConflicts.IsStreamConflict(failure));
        await secondTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(connection, id, rebuilding ? 15 : 16, rebuilding ? 2 : 3);
    }

    [Fact]
    public async Task TheLosingCreatorOfAStreamIsAStreamConflict()
    {
        var (connection, _) = await SeedAsync(postgres);
        Guid id = Guid.NewGuid();
        await using var first = Open(connection);
        await using var second = Open(connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        foreach (var database in new[] { first, second })
        {
            var store = new LedgerStore(database);
            Assert.Null(await store.GetForWritingAsync(id, cancellationToken: Token));
            await store.AppendAsync(Ledger.Create(id), Token);
        }

        await first.SaveChangesAsync(Token);
        await firstTransaction.CommitAsync(Token);
        // The loser's header INSERT meets the winner's committed primary key.
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            second.SaveChangesAsync(Token)
        );
        Assert.Equal(
            "23505",
            Assert.IsAssignableFrom<DbException>(failure.InnerException).SqlState
        );
        Assert.True(EventStreamConflicts.IsStreamConflict(failure));
        await secondTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(connection, id, 10, 1);
    }

    [Fact]
    public async Task AnotherConstraintFailureOfAStreamSaveIsNotAStreamConflict()
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(
            connection,
            "ALTER TABLE ledger.balances ADD CONSTRAINT conflict_probe CHECK (\"Version\" < 3) NOT VALID"
        );
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            database.SaveChangesAsync(Token)
        );
        Assert.Equal(
            "23514",
            Assert.IsAssignableFrom<DbException>(failure.InnerException).SqlState
        );
        Assert.False(EventStreamConflicts.IsStreamConflict(failure));
        Assert.Throws<ArgumentNullException>(() => EventStreamConflicts.IsStreamConflict(null!));
    }

    // 40001 and 40P01 stay excluded wherever they sit in the inner chain, including beneath a
    // DbException wrapper that carries no SQLSTATE. The 23514 rows keep the concurrency answer.
    [Theory]
    [InlineData("40001", "direct", false)]
    [InlineData("40P01", "direct", false)]
    [InlineData("40001", "ordinary", false)]
    [InlineData("40P01", "ordinary", false)]
    [InlineData("40001", "stateless", false)]
    [InlineData("40P01", "stateless", false)]
    [InlineData("23514", "direct", true)]
    [InlineData("23514", "stateless", true)]
    public void ExcludedStatesAreFoundThroughEveryWrapper(
        string sqlState,
        string wrapper,
        bool conflict
    )
    {
        using var database = Open("Host=localhost");
        database.Add(new LedgerStream { Id = Guid.NewGuid(), StreamType = "ledger" });
        var entries = database
            .GetService<IUpdateAdapterFactory>()
            .Create()
            .GetEntriesToSave()
            .ToArray();
        var cause = new PostgresException("injected", "ERROR", "ERROR", sqlState);
        Exception inner = wrapper switch
        {
            "ordinary" => new InvalidOperationException("wrapper", cause),
            "stateless" => new NpgsqlException("wrapper", cause),
            _ => cause,
        };
        if (wrapper == "stateless")
            Assert.Null(Assert.IsType<NpgsqlException>(inner).SqlState);
        var failure = new DbUpdateConcurrencyException("injected", inner, entries);

        Assert.Same(cause, failure.GetBaseException());
        Assert.IsType<LedgerStream>(Assert.Single(failure.Entries).Entity);
        Assert.Equal(conflict, EventStreamConflicts.IsStreamConflict(failure));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeaderAndInlineStateAreReadInOneStatement(bool rebuild)
    {
        var (connection, id) = await SeedAsync(postgres);
        var commands = new CommandTrace();
        await using var database = Open(connection, commands);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (rebuild)
            Assert.Equal(2, (await new LedgerRebuilder(database).RebuildAsync(id, Token))!.Version);
        else
            Assert.NotNull(
                await new LedgerStore(database).GetForWritingAsync(id, cancellationToken: Token)
            );

        // One statement snapshot observes both rows, so no append can commit between them.
        string[] reads = commands
            .Commands.Where(sql => sql.TrimStart().StartsWith("SELECT", StringComparison.Ordinal))
            .ToArray();
        Assert.Contains("FROM ledger.event_streams AS", reads[0], StringComparison.Ordinal);
        Assert.Contains("JOIN ledger.balances AS", reads[0], StringComparison.Ordinal);
        Assert.Single(reads, sql => sql.Contains("ledger.event_streams", StringComparison.Ordinal));
        Assert.Single(reads, sql => sql.Contains("ledger.balances", StringComparison.Ordinal));
        // The rebuilder's only other read is its bounded history.
        Assert.Equal(rebuild ? 2 : 1, reads.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InlineStateAheadOfItsHeaderIsCorruptionRatherThanAConflict(bool rebuild)
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(connection, "UPDATE ledger.balances SET \"Version\" = 3");
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (rebuild)
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new LedgerRebuilder(database).RebuildAsync(id, Token)
            );
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                new LedgerStore(database).GetForWritingAsync(id, cancellationToken: Token)
            );
        Assert.Empty(database.ChangeTracker.Entries());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task AppendTimeIsTheWriterClockClampedToTheStreamsLastAppend(int skewSeconds)
    {
        var (connection, id) = await SeedAsync(postgres);
        DateTimeOffset last;
        await using (var read = Open(connection))
            last = (await read.Set<LedgerStream>().AsNoTracking().SingleAsync(Token)).UpdatedAt;
        DateTimeOffset expected = skewSeconds < 0 ? last : last.AddSeconds(skewSeconds);

        await using (var writer = Open(connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(
                writer,
                clock: new FixedClock(last.AddSeconds(skewSeconds))
            );
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(1);
            var append = await store.AppendAsync(ledger, Token);
            Assert.Equal(expected, append.RecordedAt);
            await writer.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertCommittedAsync(connection, id, 16, 3);
        await using var fresh = Open(connection);
        Assert.Equal(
            expected,
            (await fresh.Set<LedgerStream>().AsNoTracking().SingleAsync(Token)).UpdatedAt
        );
        Assert.Equal(
            expected,
            (
                await fresh
                    .Set<StoredEventRecord>()
                    .AsNoTracking()
                    .SingleAsync(row => row.StreamVersion == 3, Token)
            ).RecordedAt
        );
        var history = await new LedgerHistoryReader(fresh).ReadAsync(
            await fresh.Set<LedgerStream>().AsNoTracking().SingleAsync(Token),
            cancellationToken: Token
        );
        Assert.Equal(3, history.Count);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepairRolledBackByTheCallerLeavesServingStateThenRecoversFresh(bool missing)
    {
        var (connection, id) = await SeedAsync(postgres);
        await ExecuteAsync(
            connection,
            missing
                ? "DELETE FROM ledger.balances"
                : "UPDATE ledger.balances SET \"State\" = '{\"Amount\":99}'"
        );
        Guid originalStamp;
        await using (var repair = Open(connection))
        {
            originalStamp = (
                await repair.Set<LedgerStream>().AsNoTracking().SingleAsync(Token)
            ).ConcurrencyStamp;
            await using var transaction = await repair.Database.BeginTransactionAsync(Token);
            await new LedgerRebuilder(repair).RebuildAsync(id, Token);
            // The rebuild saved and stopped tracking its rows; nothing is left to save.
            Assert.Empty(repair.ChangeTracker.Entries());
            Assert.Equal(0, await repair.SaveChangesAsync(Token));
            await transaction.RollbackAsync(Token);
        }
        await using (var read = Open(connection))
        {
            Assert.Equal(
                originalStamp,
                (await read.Set<LedgerStream>().SingleAsync(Token)).ConcurrencyStamp
            );
            if (missing)
                Assert.Empty(await read.Set<BalanceRow>().ToArrayAsync(Token));
            else
                Assert.Equal(
                    99,
                    (await read.Set<BalanceRow>().SingleAsync(Token))
                        .State.Deserialize<Balance>()!
                        .Amount
                );
        }
        await using var fresh = Open(connection);
        await using var freshTransaction = await fresh.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(fresh).RebuildAsync(id, Token);
        await freshTransaction.CommitAsync(Token);
        await AssertCommittedAsync(connection, id);
    }
}
