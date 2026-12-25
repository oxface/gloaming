using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// Appends and repairs whose transactions overlap another writer's. A single-writer database
// cannot run the second writer beside the first, so only the server databases derive this class;
// SqliteSingleWriterTests has what happens there instead.
public abstract class CompetingWriterBehaviour(TestDatabase provider)
{
    protected TestDatabase Provider => provider;

    [Fact]
    public async Task Append_DecidedFromCorruptState_FailsAfterASameVersionRebuild()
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
    public async Task SecondAppend_FromTheSameHead_IsAStreamConflict()
    {
        var (connection, id) = await SeedAsync(provider);
        await using var first = Open(provider, connection);
        await using var second = Open(provider, connection);
        await using var firstTransaction = await first.Database.BeginTransactionAsync(Token);
        await using var secondTransaction = await second.Database.BeginTransactionAsync(Token);
        int amount = 0;
        foreach (var database in new[] { first, second })
        {
            var store = new LedgerStore(database);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(++amount);
            await store.AppendAsync(ledger, Token);
        }

        await first.SaveChangesAsync(Token);
        await firstTransaction.CommitAsync(Token);
        var failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
            second.SaveChangesAsync(Token)
        );

        Assert.True(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
        await secondTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id, 16, 3);
    }

    [Fact]
    public async Task LostCreation_WithTheDatabaseClassifier_IsAStreamConflict()
    {
        var failure = await LoseCreationAsync();

        Assert.True(
            provider.IsUniqueViolation(Assert.IsAssignableFrom<DbException>(failure.InnerException))
        );
        Assert.True(
            EventStreamConflicts.IsStreamConflict(failure, new DatabaseUniqueViolations(provider)),
            Chain(failure)
        );
    }

    // Under SQL Server's locking read committed one statement reads no snapshot, so a load can
    // observe state that an append moved ahead of the header it read. The load reads the pair
    // again, and here the append's header commits before that second read: only a repeated
    // observation is corruption, so the load returns the append's head.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InlineStateAheadOfItsHeader_OnTheFirstRead_IsReadAgainAndLoadsTheNewHead(
        bool rebuild
    )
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

    // The limit, not the wish: the save checks the streams it appends to, not the ones it read.
    [Fact]
    public async Task Decision_FromAStreamItOnlyRead_CommitsAfterThatStreamChanged()
    {
        var (connection, read) = await SeedAsync(provider);
        Guid written = await OpenLedgerAsync(connection);
        await using var deciding = Open(provider, connection);
        await using var transaction = await deciding.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(deciding);
        var observed = (await store.GetForWritingAsync(read, cancellationToken: Token))!;
        Assert.Equal(15, observed.State!.Amount); // The decision: move only while it is positive.

        await MoveAsync(connection, read, -15);
        await StageMoveAsync(store, written, 1);
        await deciding.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);

        await AssertCommittedAsync(provider, connection, read, 0, 3);
        await AssertCommittedAsync(provider, connection, written, 11, 2);
    }

    // The README's statement, run after the other stream changed: it updates no row.
    [Fact]
    public async Task ReadStreamCheck_AfterThatStreamChanged_UpdatesNoRow()
    {
        var (connection, read) = await SeedAsync(provider);
        await using var deciding = Open(provider, connection);
        await using var transaction = await deciding.Database.BeginTransactionAsync(Token);
        var observed = (
            await new LedgerStore(deciding).GetForWritingAsync(read, cancellationToken: Token)
        )!;

        await MoveAsync(connection, read, -15);

        Assert.Equal(0, await ConfirmReadAsync(deciding, observed));
    }

    // Run first, the statement holds the header until commit: the other writer's save waits and
    // then loses its stamp check, which is an ordinary stream conflict.
    [Fact]
    public async Task ReadStreamCheck_BeforeAnotherWriterSaves_MakesThatWriterAStreamConflict()
    {
        var (connection, read) = await SeedAsync(provider);
        Guid written = await OpenLedgerAsync(connection);
        await using var deciding = Open(provider, connection);
        await using var other = Open(provider, connection);
        await using var transaction = await deciding.Database.BeginTransactionAsync(Token);
        await using var otherTransaction = await other.Database.BeginTransactionAsync(Token);
        var store = new LedgerStore(deciding);
        var observed = (await store.GetForWritingAsync(read, cancellationToken: Token))!;
        await StageMoveAsync(new LedgerStore(other), read, -15);

        Assert.Equal(1, await ConfirmReadAsync(deciding, observed));
        var losing = other.SaveChangesAsync(Token);
        await provider.WaitForBlockedSessionAsync(connection, Token);
        await StageMoveAsync(store, written, 1);
        await deciding.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);

        var failure = await Assert.ThrowsAnyAsync<DbUpdateException>(() => losing);
        Assert.True(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
        await otherTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, read);
        await AssertCommittedAsync(provider, connection, written, 11, 2);
    }

    // What EF does inside one save: the state rows, then the headers, both in one stream order that
    // does not follow the appends, and the events last. Writers of the same streams therefore take
    // the row locks in one order.
    [Fact]
    public async Task OneSave_OfSeveralStreams_UpdatesTheirRowsInOneOrderHoweverTheyWereAppended()
    {
        var (connection, first) = await SeedAsync(provider);
        Guid second = await OpenLedgerAsync(connection);

        var appended = await SaveAsync(first, second);
        var reversed = await SaveAsync(second, first);

        Assert.Equal(
            ["balances", "balances", "event_streams", "event_streams"],
            appended.Take(4).Select(row => row.Table)
        );
        Assert.All(appended.Skip(4), row => Assert.Equal("events", row.Table));
        Assert.Equal(2, appended.Take(2).Distinct().Count());
        Assert.Equal(
            appended.Take(2).Select(row => row.Stream),
            appended.Skip(2).Take(2).Select(row => row.Stream)
        );
        Assert.Equal(appended.Take(4), reversed.Take(4));
        await AssertCommittedAsync(provider, connection, first, 17, 4);
        await AssertCommittedAsync(provider, connection, second, 12, 3);

        async Task<List<(string Table, Guid? Stream)>> SaveAsync(params Guid[] streams)
        {
            var trace = new SaveTrace(streams);
            await using var database = Open(provider, connection, trace);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(database);
            foreach (Guid id in streams)
                await StageMoveAsync(store, id, 1);

            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
            return trace.Rows;
        }
    }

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

    // Another writer's whole transaction.
    protected async Task MoveAsync(string connection, Guid id, int amount)
    {
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await StageMoveAsync(new LedgerStore(database), id, amount);
        await database.SaveChangesAsync(Token);
        await transaction.CommitAsync(Token);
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

    // Two writers observe one stream as absent and create it; returns the second one's failure,
    // whose header INSERT meets the winner's committed primary key.
    protected async Task<DbUpdateException> LoseCreationAsync()
    {
        var (connection, _) = await SeedAsync(provider);
        Guid id = Guid.NewGuid();
        await using var first = Open(provider, connection);
        await using var second = Open(provider, connection);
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
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() =>
            second.SaveChangesAsync(Token)
        );
        await secondTransaction.RollbackAsync(Token);
        await AssertCommittedAsync(provider, connection, id, 10, 1);
        return failure;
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

    // The statements of a save, in order: the table each writes and, for an update, its stream.
    // A provider can insert the events of several streams in one statement.
    private sealed class SaveTrace(Guid[] streams) : DbCommandInterceptor
    {
        internal List<(string Table, Guid? Stream)> Rows { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            foreach (string statement in command.CommandText.Split(';'))
            {
                var write = Regex.Match(statement, @"(UPDATE|INSERT INTO) \S*?(\w+)[\]""]?\s");
                if (write.Success)
                    Rows.Add(
                        (
                            write.Groups[2].Value,
                            write.Groups[1].Value == "UPDATE" ? Stream(command, statement) : null
                        )
                    );
            }

            return ValueTask.FromResult(result);
        }

        private Guid Stream(DbCommand command, string statement) =>
            command
                .Parameters.Cast<DbParameter>()
                .Where(parameter =>
                    Regex.IsMatch(statement, $@"@{parameter.ParameterName.TrimStart('@')}\b")
                )
                .Select(parameter => parameter.Value)
                .OfType<Guid>()
                .Single(streams.Contains);
    }
}
