using System.Data.Common;
using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Gloaming.EventSourcing.TestSupport.RebuildConsumer;

namespace Gloaming.EventSourcing.TestSupport;

// What one load, append or repair reads, writes and refuses without a second writer. SQLite and
// PostgreSQL derive it once, SQL Server with READ_COMMITTED_SNAPSHOT on and off.
// CompetingWriterTests has the proofs that need another writer.
public abstract class StoreTests(TestDatabase provider)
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InlineStateAheadOfItsHeader_OnLoadOrRebuild_IsRejectedAsCorrupt(bool rebuild)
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

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task AppendTime_WithASkewedWriterClock_IsTheLaterOfItAndTheLastAppend(
        int skewSeconds
    )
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
}
