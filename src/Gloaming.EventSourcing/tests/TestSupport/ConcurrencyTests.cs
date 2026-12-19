using System.Data.Common;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

// Native concurrency of appends and repairs on each database; each database suite derives it once.
// On a single-writer database an open transaction holds the write lock from BEGIN, so a proof that
// needs a second writer inside the first one's transaction asserts that it cannot begin instead.
public abstract class ConcurrencyTests(TestDatabase provider)
{
    protected TestDatabase Provider => provider;

    [Fact]
    public async Task SameVersionRepairInvalidatesAWriterWhichDecidedFromCorruptState()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        var commands = new CommandTrace();
        await using var writer = Open(provider, connection, commands);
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
        if (provider.SingleWriter)
        {
            // The repair cannot begin while the writer's transaction is open, so the writer's
            // decision cannot be overtaken: it commits the decision it made.
            await AssertCompetitorCannotBeginAsync(provider, connection);
            await writer.SaveChangesAsync(Token);
            await writeTransaction.CommitAsync(Token);
            await AssertCommittedAsync(provider, connection, id, 9, 3);
            return;
        }

        await using (var repair = Open(provider, connection))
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
        Assert.Contains(
            "UPDATE " + Generated(writer, "event_streams", "ledger"),
            executedSql,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "AND " + Generated(writer, "concurrency_stamp") + " =",
            executedSql,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "AND " + Generated(writer, "version") + " =",
            executedSql,
            StringComparison.Ordinal
        );
        await writeTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
        await using var fresh = Open(provider, connection);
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
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateSql(provider, """{"Amount":99}"""));
        if (provider.SingleWriter)
        {
            // The repair's transaction holds the write lock from BEGIN, so no append can commit
            // between its capture and its save.
            await using var holder = Open(provider, connection);
            await using var holding = await holder.Database.BeginTransactionAsync(Token);
            await AssertCompetitorCannotBeginAsync(provider, connection);
            await holding.RollbackAsync(Token);
            await AssertCommittedAsync(provider, connection, id, 99);
            return;
        }

        await using var repair = Open(provider, connection);
        await using var repairTransaction = await repair.Database.BeginTransactionAsync(Token);
        await using (var writer = Open(provider, connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(writer);
            var aggregate = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            aggregate.Move(1);
            await store.AppendAsync(aggregate, Token);
            await writer.SaveChangesAsync(Token);
            // The uncommitted append holds the header row: the repair reads the old head and
            // its save waits on that lock until the append commits. Where reads wait for
            // writers, the repair's read waits instead and captures the append's head.
            var repairing = new LedgerRebuilder(repair).RebuildAsync(id, Token);
            await provider.WaitForBlockedSessionAsync(connection, Token);
            await transaction.CommitAsync(Token);
            if (provider.ReadsWaitForWriters)
                Assert.Equal(3, (await repairing)!.Version);
            else
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => repairing);
        }

        await repairTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id, 100, 3);
        await using var fresh = Open(provider, connection);
        await using var freshTransaction = await fresh.Database.BeginTransactionAsync(Token);
        Assert.Equal(3, (await new LedgerRebuilder(fresh).RebuildAsync(id, Token))!.Version);
        await freshTransaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id, 16, 3);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("repair")]
    [InlineData("missing")]
    public async Task CompetingRepairsOrWritersHaveOneNativeWinner(string writes)
    {
        var (connection, id) = await SeedAsync(provider);
        bool rebuilding = writes != "append";
        if (writes == "missing")
            await ExecuteAsync(provider, connection, DeleteStateSql(provider));

        await using var first = Open(provider, connection);
        await using var second = Open(provider, connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        if (provider.SingleWriter)
        {
            // The second writer cannot begin beside the first, so it can only decide after the
            // first commits; there is no losing writer to classify.
            await AssertCompetitorCannotBeginAsync(provider, connection);
            await firstTransaction.RollbackAsync(Token);
            return;
        }

        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        DbUpdateException failure;
        if (rebuilding)
        {
            // Each rebuild saves; the second reads the first's old head, then waits on its lock.
            // With the state missing, both insert it and the second can lose on its key.
            await new LedgerRebuilder(first).RebuildAsync(id, Token);
            var losing = new LedgerRebuilder(second).RebuildAsync(id, Token);
            await provider.WaitForBlockedSessionAsync(connection, Token);
            await firstTransaction.CommitAsync(Token);
            if (provider.ReadsWaitForWriters)
            {
                // The second rebuild's read waits for the first's commit instead, and then
                // captures the repaired head, so there is no loser.
                Assert.Equal(2, (await losing)!.Version);
                await secondTransaction.RollbackAsync(Token);
                await AssertCommittedAsync(provider, connection, id, 15, 2);
                return;
            }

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

        // A lost race to insert missing state is a unique violation. The SQLSTATE overload
        // recognizes it only where the driver reports SqlState (Npgsql); the database's own rule
        // recognizes it on every database.
        Assert.True(
            EventStreamConflicts.IsStreamConflict(failure, new DatabaseUniqueViolations(provider)),
            Chain(failure)
        );
        Assert.True(
            EventStreamConflicts.IsStreamConflict(failure)
                == (writes != "missing" || provider.ReportsSqlState),
            Chain(failure)
        );
        await secondTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(
            provider,
            connection,
            id,
            rebuilding ? 15 : 16,
            rebuilding ? 2 : 3
        );
    }

    [Fact]
    public async Task ALosingCreatorIsClassifiedWithTheDatabasesUniqueViolationRule()
    {
        var (connection, _) = await SeedAsync(provider);
        Guid id = Guid.NewGuid();
        await using var first = Open(provider, connection);
        await using var second = Open(provider, connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        if (provider.SingleWriter)
        {
            // The second creator cannot begin, so it cannot observe the stream as absent while
            // the first creates it.
            await AssertCompetitorCannotBeginAsync(provider, connection);
            await firstTransaction.RollbackAsync(Token);
            return;
        }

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
        Assert.True(
            provider.IsUniqueViolation(Assert.IsAssignableFrom<DbException>(failure.InnerException))
        );
        // The SQLSTATE overload recognizes a unique violation only where the driver reports
        // SqlState; SqlClient leaves it null. The database's own rule recognizes it everywhere.
        Assert.True(
            EventStreamConflicts.IsStreamConflict(failure, new DatabaseUniqueViolations(provider)),
            Chain(failure)
        );
        Assert.True(
            EventStreamConflicts.IsStreamConflict(failure) == provider.ReportsSqlState,
            Chain(failure)
        );
        await secondTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id, 10, 1);
    }

    [Fact]
    public async Task AnotherConstraintFailureOfAStreamSaveIsNotAStreamConflict()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(
            provider,
            connection,
            provider.AddCheckSql("ledger", "balances", "conflict_probe", row =>
                $"{row}{provider.Quote("Version")} < 3"
            )
        );
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(database);
        var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
        ledger.Move(1);
        await store.AppendAsync(ledger, Token);
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            database.SaveChangesAsync(Token)
        );
        Assert.True(
            provider.IsCheckViolation(Assert.IsAssignableFrom<DbException>(failure.InnerException))
        );
        Assert.False(EventStreamConflicts.IsStreamConflict(failure));
        Assert.False(
            EventStreamConflicts.IsStreamConflict(failure, new DatabaseUniqueViolations(provider))
        );
        Assert.Throws<ArgumentNullException>(() => EventStreamConflicts.IsStreamConflict(null!));
        Assert.Throws<ArgumentNullException>(() =>
            EventStreamConflicts.IsStreamConflict(failure, null!)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeaderAndInlineStateAreReadInOneStatement(bool rebuild)
    {
        var (connection, id) = await SeedAsync(provider);
        var commands = new CommandTrace();
        await using var database = Open(provider, connection, commands);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        if (rebuild)
            Assert.Equal(2, (await new LedgerRebuilder(database).RebuildAsync(id, Token))!.Version);
        else
            Assert.NotNull(
                await new LedgerStore(database).GetForWritingAsync(id, cancellationToken: Token)
            );

        // A healthy load reads both rows in one statement; only a pair whose versions disagree
        // is read again.
        string streams = Generated(database, "event_streams", "ledger");
        string balances = Generated(database, "balances", "ledger");
        string[] reads = commands
            .Commands.Where(sql => sql.TrimStart().StartsWith("SELECT", StringComparison.Ordinal))
            .ToArray();
        Assert.Contains($"FROM {streams} AS", reads[0], StringComparison.Ordinal);
        Assert.Contains($"JOIN {balances} AS", reads[0], StringComparison.Ordinal);
        Assert.Single(reads, sql => sql.Contains(streams, StringComparison.Ordinal));
        Assert.Single(reads, sql => sql.Contains(balances, StringComparison.Ordinal));
        // The rebuilder's only other read is its bounded history.
        Assert.Equal(rebuild ? 2 : 1, reads.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InlineStateAheadOfItsHeaderIsCorruptionRatherThanAConflict(bool rebuild)
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateVersionSql(provider, 3));
        await using var database = Open(provider, connection);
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

    // Under SQL Server's locking read committed one statement reads no snapshot, so a load can
    // observe state that an append moved ahead of the header it read. The load reads the pair
    // again, and here the append's header commits before that second read: only a repeated
    // observation is corruption, so the load returns the append's head.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StateAheadOfItsHeaderOnlyOnceIsReadAgainRatherThanCorruption(bool rebuild)
    {
        var (connection, id) = await SeedAsync(provider);
        DateTimeOffset appended;
        await using (var setup = Open(provider, connection))
        {
            var header = await setup.Set<LedgerStream>().SingleAsync(row => row.Id == id, Token);
            var balance = await setup
                .Set<BalanceRow>()
                .SingleAsync(row => row.LedgerId == id, Token);
            appended = header.UpdatedAt.AddSeconds(1);
            balance.Version = 3;
            balance.RecordedAt = appended;
            balance.State = JsonSerializer.SerializeToElement(new Balance(16));
            await setup.SaveChangesAsync(Token);
        }

        if (provider.SingleWriter)
        {
            // An open transaction excludes the append that would bring the header up.
            await using var holder = Open(provider, connection);
            await using var holding = await holder.Database.BeginTransactionAsync(Token);
            await AssertCompetitorCannotBeginAsync(provider, connection);
            return;
        }

        var completion = new HeaderCompletion(() =>
        {
            using var writer = Open(provider, connection);
            var header = writer.Set<LedgerStream>().Single(row => row.Id == id);
            header.Version = 3;
            header.UpdatedAt = appended;
            header.ConcurrencyStamp = Guid.NewGuid();
            writer.Add(
                new StoredEventRecord
                {
                    EventId = Guid.CreateVersion7(appended),
                    StreamId = id,
                    StreamVersion = 3,
                    EventName = "movement",
                    SchemaVersion = 1,
                    RecordedAt = appended,
                    Payload = JsonSerializer.SerializeToElement(new Movement(1)),
                }
            );
            writer.SaveChanges();
        });
        await using var database = Open(provider, connection, completion);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        long loaded = rebuild
            ? (await new LedgerRebuilder(database).RebuildAsync(id, Token))!.Version
            : (
                await new LedgerStore(database).GetForWritingAsync(id, cancellationToken: Token)
            )!.Version;

        Assert.Equal(3, loaded);
        Assert.Equal(2, completion.Reads);
        await transaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id, 16, 3);
    }

    // Before the load's second read of the header and its state, commits the append's header.
    private sealed class HeaderCompletion(Action complete) : DbCommandInterceptor
    {
        internal int Reads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (
                command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.Ordinal)
                && command.CommandText.Contains("balances", StringComparison.Ordinal)
                && ++Reads == 2
            )
                complete();

            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task AppendTimeIsTheWriterClockClampedToTheStreamsLastAppend(int skewSeconds)
    {
        var (connection, id) = await SeedAsync(provider);
        DateTimeOffset last;
        await using (var read = Open(provider, connection))
            last = (await read.Set<LedgerStream>().AsNoTracking().SingleAsync(Token)).UpdatedAt;

        DateTimeOffset expected = skewSeconds < 0 ? last : last.AddSeconds(skewSeconds);

        await using (var writer = Open(provider, connection))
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

        await AssertCommittedAsync(provider, connection, id, 16, 3);
        await using var fresh = Open(provider, connection);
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
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(
            provider,
            connection,
            missing ? DeleteStateSql(provider) : SetStateSql(provider, """{"Amount":99}""")
        );
        Guid originalStamp;
        await using (var repair = Open(provider, connection))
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

        await using (var read = Open(provider, connection))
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

        await using var fresh = Open(provider, connection);
        await using var freshTransaction = await fresh.Database.BeginTransactionAsync(Token);
        await new LedgerRebuilder(fresh).RebuildAsync(id, Token);
        await freshTransaction.CommitAsync(Token);
        await AssertCommittedAsync(provider, connection, id);
    }
}
