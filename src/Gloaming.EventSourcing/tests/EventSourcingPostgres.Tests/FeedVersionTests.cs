using System.Text.Json;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.EventSourcing.Postgres.Tests;

// PostgreSQL checks a stream's versions when the transaction commits, so the order of the inserts
// within it doesn't matter.
public sealed class FeedVersionTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);
    private readonly PostgresFeedHarness _harness = new(postgres);

    [Fact]
    public async Task Commit_AfterAGap_IsRefusedAndKeepsNothingOfTheTransaction()
    {
        string connection = await _harness.CreateAsync();
        await using var session = await _harness.OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(Token);
        await _harness.ReviewAsync(transaction, "tenant", "r1", 1);
        await _harness.LedgerAsync(transaction, 1, 10);
        await _harness.LedgerAsync(transaction, 3, 10);

        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            transaction.CommitAsync(Token)
        );

        Assert.Equal(PostgresErrorCodes.RaiseException, refused.SqlState);
        foreach (string table in new[] { "app.ledger", "app.reviews", "feed.feed_entries" })
            Assert.Equal(0, await _harness.CountAsync(connection, table));

        Assert.Equal(
            1,
            (await _harness.ReadAsync(connection, _harness.Start, Limits)).ObservedHead
        );
    }

    // EF inserts the event that refers to the added row after the one that follows it.
    [Fact]
    public async Task Append_ThatEfReordersInOneSave_IsReadInVersionOrder()
    {
        string connection = await JournalStore.CreateAsync(_harness);
        var id = Guid.NewGuid();
        var fact = JsonSerializer.SerializeToElement(1);
        await JournalStore.AppendAsync(_harness, connection, id, [fact]);

        await JournalStore.AppendAsync(
            _harness,
            connection,
            id,
            ["proof.added", fact],
            new() { Name = "proof.added" }
        );

        Assert.Equal(
            "1,3,2",
            await _harness.ScalarAsync(
                connection,
                "SELECT string_agg(version::text, ',' ORDER BY ctid) FROM feed.feed_entries"
            )
        );
        var page = await _harness.ReadAsync(connection, _harness.Start, Limits);
        Assert.Equal([1L, 2L, 3L], page.Events.Select(x => x.Version));
    }

    [Fact]
    public async Task ImmediateConstraints_InATransaction_CheckEachLaterEventAtItsInsert()
    {
        string connection = await _harness.CreateAsync();
        await using var session = (NpgsqlConnection)await _harness.OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(Token);
        await _harness.LedgerAsync(transaction, 2, 10);
        await _harness.LedgerAsync(transaction, 1, 10);
        await using (
            var immediate = new NpgsqlCommand("SET CONSTRAINTS ALL IMMEDIATE", session, transaction)
        )
            await immediate.ExecuteNonQueryAsync(Token);

        await _harness.LedgerAsync(transaction, 3, 10);

        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            _harness.LedgerAsync(transaction, 5, 10)
        );

        Assert.Equal(PostgresErrorCodes.RaiseException, refused.SqlState);
    }

    // A source without a unique key over the stream and version leaves a repeated version to the
    // feed. A writer that retries after a unique violation still sees one.
    [Theory]
    [InlineData(1, PostgresErrorCodes.UniqueViolation)]
    [InlineData(0, PostgresErrorCodes.CheckViolation)]
    public async Task StreamVersion_RepeatedOrBelowOne_FailsAtTheInsertOnTheFeedsOwnConstraint(
        long version,
        string sqlState
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.SqlAsync(
            connection,
            "ALTER TABLE app.ledger DROP CONSTRAINT ledger_stream_id_version_key"
        );
        await _harness.LedgerAsync(connection, 1, 10);
        await using var session = await _harness.OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(Token);

        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            _harness.LedgerAsync(transaction, version, 5)
        );

        Assert.Equal((sqlState, "feed_entries"), (refused.SqlState, refused.TableName));
    }

    // After a VACUUM, the statistics of a feed with one event favour the primary key, and a session
    // keeps the plans it made then. VACUUM marks the page as all-visible only when the commit of
    // that event is on disk, so a synchronous commit comes first. Each captured event needs two
    // lookups.
    [Fact]
    public async Task VersionCheck_OnAFeedVacuumedWithOneEvent_ReadsOnlyTheUniqueIndex()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await _harness.SqlAsync(
            connection,
            "SET synchronous_commit = on; CREATE TABLE app.flush()"
        );
        await _harness.SqlAsync(connection, "VACUUM ANALYZE feed.feed_entries");
        await using var session = await _harness.OpenAsync(connection);
        for (int version = 2; version <= 7; version++)
        {
            await using var single = await session.BeginTransactionAsync(Token);
            await _harness.LedgerAsync(single, version, 5);
            await single.CommitAsync(Token);
        }

        // The session otherwise hands in its counts between transactions at times of its own.
        await using (var flush = session.CreateCommand())
        {
            flush.CommandText = "SELECT pg_stat_force_next_flush()";
            await flush.ExecuteNonQueryAsync(Token);
        }

        await using var transaction = await session.BeginTransactionAsync(Token);
        for (int version = 8; version <= 17; version++)
            await _harness.LedgerAsync(transaction, version, 5);

        await using var scans = session.CreateCommand();
        scans.Transaction = transaction;
        scans.CommandText = """
            SET CONSTRAINTS ALL IMMEDIATE;
            SELECT pg_stat_get_xact_numscans('feed.feed_entries'::regclass),
                pg_stat_get_xact_numscans('feed.feed_entries_pkey'::regclass),
                pg_stat_get_xact_numscans('feed.feed_entries_source_stream_sort_version_key'::regclass)
            """;
        await using var reader = await scans.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        Assert.Equal((0L, 0L, 20L), (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
    }
}
