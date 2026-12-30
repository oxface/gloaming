using System.Data.Common;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// What one load, append or repair reads, writes and refuses without a second writer; each
// database derives it once. CompetingWriterBehaviour has the proofs that need another writer.
public abstract class StoreBehaviour(TestDatabase provider)
{
    [Fact]
    public async Task CheckViolation_OnAStreamSave_IsNotRecognizedAsALostRace()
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
    public async Task HeaderAndInlineState_OnAHealthyLoadOrRebuild_AreReadInOneStatement(
        bool rebuild
    )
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

    [Fact]
    public async Task InlineStateAheadOfItsHeader_OnLoad_IsRejectedAsCorrupt()
    {
        var (connection, id) = await SeedAsync(provider);
        await ExecuteAsync(provider, connection, SetStateVersionSql(provider, 3));
        await using var database = Open(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new LedgerStore(database).GetForWritingAsync(id, cancellationToken: Token)
        );
        Assert.Empty(database.ChangeTracker.Entries());
    }

    // The append updates the row its own load read, not the one an earlier load of the stream read.
    [Fact]
    public async Task SecondLoad_AfterTheStreamAdvanced_AppendsWithTheFreshStateRow()
    {
        var (connection, id) = await SeedAsync(provider);
        await using (var database = Open(provider, connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(database);
            Assert.NotNull(await store.GetForWritingAsync(id, cancellationToken: Token));

            var other = new LedgerStore(database);
            var advanced = (await other.GetForWritingAsync(id, cancellationToken: Token))!;
            advanced.Move(1);
            await other.AppendAsync(advanced, Token);
            await database.SaveChangesAsync(Token);
            database.ChangeTracker.Clear();

            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(2);
            await store.AppendAsync(ledger, Token);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await AssertCommittedAsync(provider, connection, id, 18, 4);
    }

    // The limit, not the wish: an append that commits between the header and the state row makes a
    // healthy read fail. The row alone is one statement and carries its own version and time.
    [Fact]
    public async Task StateRow_ReadAfterAnAppendOvertookItsHeader_IsRefusedByTheReaderButCompleteAlone()
    {
        var (connection, id) = await SeedAsync(provider);
        await using var query = Open(provider, connection);
        var header = await query.Set<LedgerStream>().AsNoTracking().SingleAsync(Token);
        await using (var writer = Open(provider, connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(writer);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            ledger.Move(1);
            await store.AppendAsync(ledger, Token);
            await writer.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        var refused = await Assert.ThrowsAsync<StreamVersionMismatchException>(() =>
            new InlineStateReader<LedgerStream, BalanceRow>(query).ReadAsync(header, Token)
        );
        Assert.Equal(
            (id, 2L, 3L),
            (refused.StreamId, refused.ExpectedVersion, refused.ObservedVersion)
        );

        var current = await query
            .Set<BalanceRow>()
            .AsNoTracking()
            .SingleAsync(row => row.LedgerId == id, Token);
        Assert.Equal(3, current.Version);
        Assert.Equal(16, current.State.Deserialize<Balance>()!.Amount);
    }

    [Fact]
    public async Task AppendTime_WithAWriterClockAheadOfTheLastAppend_IsTheClocksTime()
    {
        var (connection, id) = await SeedAsync(provider);
        DateTimeOffset last;
        await using (var read = Open(provider, connection))
            last = (await read.Set<LedgerStream>().AsNoTracking().SingleAsync(Token)).UpdatedAt;

        DateTimeOffset expected = last.AddSeconds(1);

        await using (var writer = Open(provider, connection))
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(Token);
            var store = new LedgerStore(writer, clock: new FixedClock(expected));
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
}
