using System.Data.Common;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.EventSourcing.FeedProof;
using Gloaming.EventSourcing.Sqlite;
using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The SQLite feed's weaker contract: one position per captured row, capture that refuses a
// stream's rows out of version order, and turns and activations that hold the single database
// writer for their whole transaction.
public sealed class SqliteFeedTests(SqliteFixture sqlite)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);
    private readonly SqliteFeedHarness harness = new(sqlite);

    [Fact]
    public async Task CaptureRefusesAStreamVersionOutOfOrderAndRollsBackTheWrite()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        // A gap in the stream, then a new stream that does not start at 1; the source's own
        // unique key already refuses a repeated version.
        foreach (var (version, stream) in new[] { (3L, StreamId), (2L, Guid.NewGuid()) })
        {
            var refused = await Assert.ThrowsAsync<SqliteException>(() =>
                harness.LedgerAsync(connection, version, 5, stream: stream)
            );
            Assert.Equal(19, refused.SqliteErrorCode);
            Assert.Contains("Feed capture requires each stream's next version", refused.Message);
        }

        Assert.Equal(1, await harness.CountAsync(connection, harness.Table("ledger")));
        await harness.LedgerAsync(connection, 2, 5);
        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal([1L, 2L], page.Events.Select(x => x.Version));
        // One position per row; the empty baseline left position 1 empty.
        Assert.Equal([2L, 3L], page.Events.Select(x => x.Position));
    }

    // EF orders one save's inserts into a table by primary key. The event store assigns its
    // version 7 ids in version order, so an append of many events in one millisecond reaches the
    // capture trigger in version order.
    [Fact]
    public async Task AnEventStoreAppendOfManyEventsInOneSaveIsCapturedInVersionOrder()
    {
        var database = new SqliteDatabase(sqlite);
        var (connection, id) = await RebuildConsumer.SeedAsync(database);
        await harness.InstallAsync(
            connection,
            [
                new EventFeedSource(
                    "ledger",
                    "main",
                    "events",
                    [
                        new("event_id", EventFeedColumnType.Uuid),
                        new("stream_id", EventFeedColumnType.Uuid),
                        new("stream_version", EventFeedColumnType.WholeNumber),
                        new("event_name", EventFeedColumnType.Text),
                        new("schema_version", EventFeedColumnType.WholeNumber),
                        new("recorded_at", EventFeedColumnType.Timestamp),
                        new("payload", EventFeedColumnType.Json),
                    ],
                    ["stream_id"],
                    "stream_version",
                    ["event_id"]
                ),
            ]
        );
        await using (var context = RebuildConsumer.Open(database, connection))
        await using (var transaction = await context.Database.BeginTransactionAsync(Token))
        {
            var store = new LedgerStore(context);
            var ledger = (await store.GetForWritingAsync(id, cancellationToken: Token))!;
            for (int amount = 1; amount <= 40; amount++)
                ledger.Move(amount);

            await store.AppendAsync(ledger, Token);
            await context.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        var page = await harness.ReadAsync(connection, harness.Start, new(64, 1024 * 1024));
        Assert.Equal(
            Enumerable.Range(1, 42).Select(x => (long)x),
            page.Events.Select(x => x.Version)
        );
        Assert.All(page.Events, item => Assert.Equal(id, item.StreamKey[0].GetGuid()));
        Assert.Equal(
            Enumerable.Range(1, 40),
            page.Events.Skip(2)
                .Select(x => x.Envelope.GetProperty("payload").GetProperty("Amount").GetInt32())
        );
    }

    // A turn holds the database write lock from its first statement until its transaction ends,
    // so every writer, business writes included, waits out its own busy timeout.
    [Fact]
    public async Task ATurnExcludesEveryWriterUntilItsTransactionEnds()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = harness.Services(connection);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = new Inline(
            async (_, _, _, token) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }
        );
        var turn = harness.Runner(services).ProjectNextAsync(Ledger(), holding, Limits, Token);
        try
        {
            await entered.Task.WaitAsync(Token);
            string impatient = harness.Database.WithWriterWait(connection, 1);
            var excluded = await Assert.ThrowsAsync<SqliteException>(() =>
                harness.LedgerAsync(impatient, 2, 5)
            );
            Assert.True(harness.Database.IsWriterExcluded(excluded));

            // A second turn waits for the same lock and fails with the driver's busy error; it
            // never returns Busy.
            await using var others = harness.Services(impatient);
            var second = await harness
                .Runner(others)
                .ProjectNextAsync(Ledger("v2"), LedgerProjection, Limits, Token);
            Assert.Equal(ProjectionTurnStatus.Failed, second.Status);
            Assert.True(
                harness.Database.IsWriterExcluded(
                    Assert.IsAssignableFrom<DbException>(second.Error)
                )
            );
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(ProjectionTurnStatus.Applied, (await turn).Status);
        await harness.LedgerAsync(connection, 2, 5);
        Assert.Equal(2, await harness.CountAsync(connection, harness.Table("ledger")));
    }

    [Fact]
    public void InstallationRefusesASourceOutsideTheFeedsDatabase()
    {
        var other = Sources("other");
        Assert.Equal(
            "Place every SQLite feed source in the feed's database. (Parameter 'sources')",
            Assert
                .Throws<ArgumentException>(() =>
                    SqliteEventFeedSchema.Create(SqliteFeedHarness.FeedLocation, other)
                )
                .Message
        );
    }

    [Theory]
    [InlineData(
        "ALTER TABLE ledger RENAME COLUMN payload TO body",
        "Feed source columns require their declared types and nonnullable keys and version"
    )]
    [InlineData(
        "CREATE TABLE swap(id TEXT NOT NULL, stream_id TEXT NOT NULL, version INTEGER NOT NULL, name TEXT NOT NULL, schema INTEGER NOT NULL, recorded_at TEXT NOT NULL, payload TEXT NOT NULL, PRIMARY KEY(id, version)); DROP TABLE ledger; ALTER TABLE swap RENAME TO ledger",
        "Feed event key must be the complete primary key in declared order"
    )]
    [InlineData(
        "INSERT INTO ledger VALUES('not-a-uuid', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, '2026-01-01 00:00:00+00:00', '{}')",
        "Feed source rows require valid declared column values"
    )]
    // SQLite's date functions also accept 'now' and a date alone; the feed accepts only an instant.
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, 'now', '{}')",
        "Feed source rows require valid declared column values"
    )]
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, '2026-01-01', '{}')",
        "Feed source rows require valid declared column values"
    )]
    // They also roll an impossible date or an hour of 24 over instead of refusing it.
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, '2026-02-30 01:02:03+00:00', '{}')",
        "Feed source rows require valid declared column values"
    )]
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, '2026-01-01T24:30:00Z', '{}')",
        "Feed source rows require valid declared column values"
    )]
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 2, 'ledger.adjusted', 1, '2026-01-01 00:00:00+00:00', '{}')",
        "Feed baseline requires contiguous positive per-stream history"
    )]
    public async Task UnsupportedSourceShapeOrRowsRollBackInstallation(
        string change,
        string message
    )
    {
        string connection = await harness.CreateAsync(install: false);
        await harness.SqlAsync(connection, change);
        var refused = await Assert.ThrowsAsync<SqliteException>(() =>
            harness.InstallAsync(connection)
        );
        Assert.Contains(message, refused.Message);
        Assert.Null(
            await harness.ScalarAsync(
                connection,
                "SELECT name FROM sqlite_schema WHERE name IN ('feed_head', 'feed_entries') OR type = 'trigger'"
            )
        );
    }
}
