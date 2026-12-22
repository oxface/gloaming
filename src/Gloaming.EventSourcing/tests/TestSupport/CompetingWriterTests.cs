using System.Data.Common;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

// Appends and repairs whose transactions overlap another writer's. A single-writer database
// cannot run the second writer beside the first, so only the server databases derive this class;
// SqliteSingleWriterTests has what happens there instead.
public abstract class CompetingWriterTests(TestDatabase provider)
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
}
