using System.Data.Common;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.EventSourcing.FeedProof;
using Gloaming.EventSourcing.Sqlite;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The SQLite feed's weaker contract: one position per captured row, capture that refuses a
// stream's rows out of version order, and turns and activations that hold the single database
// writer for their whole transaction.
public sealed class SqliteFeedTests(SqliteFixture sqlite)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    // SQLITE_CONSTRAINT_TRIGGER: the feed's own checks raise it. A unique or primary key of the
    // source gives another extended code.
    private const int RaisedByATrigger = 1811;

    private readonly SqliteFeedHarness _harness = new(sqlite);

    [Fact]
    public async Task StreamVersion_OutOfOrder_IsRejectedOnCaptureAndNotStored()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        // A gap in the stream, then a new stream that does not start at 1; the source's own
        // unique key already refuses a repeated version.
        foreach (var (version, stream) in new[] { (3L, StreamId), (2L, Guid.NewGuid()) })
        {
            var refused = await Assert.ThrowsAsync<SqliteException>(() =>
                _harness.LedgerAsync(connection, version, 5, stream: stream)
            );
            Assert.Equal(RaisedByATrigger, refused.SqliteExtendedErrorCode);
        }

        Assert.Equal(1, await _harness.CountAsync(connection, _harness.Table("ledger")));
        await _harness.LedgerAsync(connection, 2, 5);
        var page = await _harness.ReadAsync(connection, _harness.Start, Limits);
        Assert.Equal([1L, 2L], page.Events.Select(x => x.Version));
        // One position per row; the empty baseline left position 1 empty.
        Assert.Equal([2L, 3L], page.Events.Select(x => x.Position));
    }

    // A writer's conflict policy also governs the constraints of the trigger's own insert, so
    // capture raises each refusal itself: under every policy the refused statement keeps neither
    // its source row nor a head advance, and the next valid write takes the next position.
    public static TheoryData<string> Policies =>
        ["INSERT", "INSERT OR ABORT", "INSERT OR FAIL", "INSERT OR IGNORE", "INSERT OR ROLLBACK"];

    public static TheoryData<string, string> OversizedKeys
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (string policy in Policies)
            foreach (string key in new[] { "stream", "event", "multibyte stream" })
                data.Add(policy, key);

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(OversizedKeys))]
    public async Task Key_At512BytesOrOneOver_IsCapturedOnlyAt512UnderEverySupportedInsertForm(
        string policy,
        string key
    )
    {
        string connection = await _harness.CreateAsync();
        // The stream key ["a","<review>"] adds 8 bytes to the review's, the event key
        // ["<tenant>","<uuid>"] 43 to the tenant's; 'é' is two UTF-8 bytes.
        (string Tenant, string Review) Row(int extra) =>
            key switch
            {
                "stream" => ("a", new string('b', 504 + extra)),
                "event" => (new string('a', 469 + extra), "b"),
                _ => ("a", new string('é', 252 + extra)),
            };

        var (tenant, review) = Row(1);
        var refused = await Assert.ThrowsAsync<SqliteException>(() =>
            _harness.SqlAsync(connection, Review(policy, tenant, LedgerId, review))
        );
        Assert.Equal(RaisedByATrigger, refused.SqliteExtendedErrorCode);
        await AssertCapturedAsync(connection, 0);

        (tenant, review) = Row(0);
        await _harness.SqlAsync(connection, Review(policy, tenant, LedgerId, review));
        await AssertCapturedAsync(connection, 1);
    }

    // The source's text primary key compares UUIDs in binary, but the event key renders them in
    // lower case, so two ids that differ only in case would share an event key.
    [Theory]
    [MemberData(nameof(Policies))]
    public async Task EventKey_RenderingLikeAnotherRows_IsRejectedUnderEverySupportedInsertForm(
        string policy
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.SqlAsync(connection, Review("INSERT", "a", LedgerId, "one"));
        var refused = await Assert.ThrowsAsync<SqliteException>(() =>
            _harness.SqlAsync(connection, Review(policy, "a", LedgerId.ToLowerInvariant(), "two"))
        );
        Assert.Equal(RaisedByATrigger, refused.SqliteExtendedErrorCode);
        await AssertCapturedAsync(connection, 1);

        await _harness.SqlAsync(connection, Review(policy, "a", OtherId, "two"));
        await AssertCapturedAsync(connection, 2);
    }

    private const string LedgerId = "0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4";
    private const string OtherId = "F0E1D2C3-B4A5-4968-8776-655443322110";

    private static string Review(string policy, string tenant, string id, string review) =>
        $"{policy} INTO reviews VALUES('{tenant}', '{id}', '{review}', 1, 'review.contributed', 1, '{{}}')";

    // Every committed source row has its entry and nothing else advanced the head.
    private async Task AssertCapturedAsync(string connection, long rows)
    {
        Assert.Equal(rows, await _harness.CountAsync(connection, _harness.Table("reviews")));
        Assert.Equal(
            rows,
            await _harness.CountAsync(connection, _harness.FeedTable("feed_entries"))
        );
        Assert.Equal(
            rows + 1,
            Convert.ToInt64(
                await _harness.ScalarAsync(connection, "SELECT position FROM feed_head"),
                System.Globalization.CultureInfo.InvariantCulture
            )
        );
        var page = await _harness.ReadAsync(connection, _harness.Start, Limits);
        Assert.Equal(rows, page.Events.Count);
        Assert.Equal(rows + 1, page.ObservedHead);
        Assert.Equal(rows + 1, page.Next.Position);
    }

    // EF orders one save's inserts into a table by primary key. The event store assigns its
    // version 7 ids in version order, so an append of many events in one millisecond reaches the
    // capture trigger in version order.
    [Fact]
    public async Task ManyEventAppend_InOneSave_IsCapturedInVersionOrder()
    {
        var database = new SqliteDatabase(sqlite);
        var (connection, id) = await RebuildConsumer.SeedAsync(database);
        await _harness.InstallAsync(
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

        var page = await _harness.ReadAsync(connection, _harness.Start, new(64, 1024 * 1024));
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
    public async Task WriterAndSecondTurn_WhileATurnIsOpen_FailBusy()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var services = _harness.Services(connection);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = new Inline(
            async (_, _, _, token) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }
        );
        var turn = _harness.Runner(services).ProjectNextAsync(Ledger(), holding, Limits, Token);
        try
        {
            await entered.Task.WaitAsync(Token);
            string impatient = _harness.Database.WithWriterWait(connection, 1);
            var excluded = await Assert.ThrowsAsync<SqliteException>(() =>
                _harness.LedgerAsync(impatient, 2, 5)
            );
            Assert.True(_harness.Database.IsWriterExcluded(excluded));

            // A second turn waits for the same lock and fails with the driver's busy error; it
            // never returns Busy.
            await using var others = _harness.Services(impatient);
            var second = await Assert.ThrowsAnyAsync<DbException>(() =>
                _harness
                    .Runner(others)
                    .ProjectNextAsync(Ledger("v2"), LedgerProjection, Limits, Token)
            );
            Assert.True(_harness.Database.IsWriterExcluded(second));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(ProjectionTurnStatus.Applied, (await turn).Status);
        await _harness.LedgerAsync(connection, 2, 5);
        Assert.Equal(2, await _harness.CountAsync(connection, _harness.Table("ledger")));
    }

    // The driver clears the connection of an ended transaction, so the feed refuses it, and says
    // which operation it was, before any statement. Npgsql refuses the transaction itself.
    [Fact]
    public async Task FeedOperations_AfterTheirTransactionEnded_AreRefusedByName()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var session = await _harness.OpenAsync(connection);
        await using var ended = await session.BeginTransactionAsync(Token);
        await ended.CommitAsync(Token);

        await RefusedAsync("feed turn", () =>
            _harness.Feed.ProjectNextAsync(ended, Ledger(), new NoOutput(), Limits, Token)
        );
        await RefusedAsync("activation", () =>
            _harness.Feed.ActivateAsync(ended, "ledger", "v1", null, Token)
        );
        await RefusedAsync("feed read", () =>
            _harness.Feed.ReadAsync(session, ended, _harness.Start, Limits, Token)
        );

        static async Task RefusedAsync(string operation, Func<Task> call) =>
            Assert.Contains(
                operation,
                (await Assert.ThrowsAsync<InvalidOperationException>(call)).Message
            );
    }

    // A feed command is a plain ADO.NET command on the caller's connection, so the connection
    // records each one it creates and the timeout is read without waiting for one.
    [Fact]
    public async Task FeedCommand_InATurnActivationOrRead_HasTheConnectionStringsCommandTimeout()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var session = new RecordingConnection(
            new SqliteConnectionStringBuilder(connection) { DefaultTimeout = 77 }.ConnectionString
        );
        await session.OpenAsync(Token);
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            var turn = await _harness.Feed.ProjectNextAsync(
                transaction,
                Ledger(),
                new NoOutput(),
                Limits,
                Token
            );
            Assert.Equal(ProjectionTurnStatus.Applied, turn.Status);
            var activation = await _harness.Feed.ActivateAsync(
                transaction,
                "ledger",
                "v1",
                null,
                Token
            );
            Assert.Equal(ActivationStatus.Activated, activation.Status);
            await transaction.CommitAsync(Token);
        }

        await _harness.Feed.ReadAsync(session, null, _harness.Start, Limits, Token);

        // Every feed command names a table in "main"; the driver's BEGIN and COMMIT do not. The turn
        // makes 5, the activation 6 and the read 1: a command this connection did not create or a
        // step that stopped running changes the count.
        var feed = session.Commands.Where(x => x.CommandText.Contains("\"main\"."));
        Assert.Equal(Enumerable.Repeat(77, 12), feed.Select(x => x.CommandTimeout));
    }

    // EF's SQLite provider makes its configured timeout the default of a connection passed to
    // UseSqlite, not of one set with SetDbConnection, and a feed command takes its connection's
    // default.
    [Theory]
    [InlineData(5, false, 5)]
    [InlineData(null, false, 77)]
    [InlineData(5, true, 77)]
    public async Task FeedCommand_InAnEfRunnerTurn_HasEfsConfiguredTimeoutOrElseTheConnectionStrings(
        int? configured,
        bool setOnContext,
        int expected
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var session = new RecordingConnection(
            new SqliteConnectionStringBuilder(connection) { DefaultTimeout = 77 }.ConnectionString
        );
        await using var services = new ServiceCollection()
            .AddScoped(_ =>
            {
                var options = new DbContextOptionsBuilder<Views>();
                if (setOnContext)
                    options.UseSqlite(ef => ef.CommandTimeout(configured));
                else
                    options.UseSqlite(session, ef => ef.CommandTimeout(configured));
                var context = new Views(options.Options);
                if (setOnContext)
                    context.Database.SetDbConnection(session);
                return context;
            })
            .BuildServiceProvider();

        var turn = await _harness
            .Runner(services)
            .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);

        Assert.Equal(ProjectionTurnStatus.Applied, turn.Status);
        // The turn's 5; the runner's save names its table without "main".
        var feed = session.Commands.Where(x => x.CommandText.Contains("\"main\"."));
        Assert.Equal(Enumerable.Repeat(expected, 5), feed.Select(x => x.CommandTimeout));
    }

    [Fact]
    public async Task SetCommandTimeout_OnAnOpenContext_LeavesTheConnectionsDefaultTimeout()
    {
        await using var session = new SqliteConnection("Data Source=:memory:;Default Timeout=77");
        await using var context = new Views(
            new DbContextOptionsBuilder<Views>().UseSqlite(session).Options
        );
        await context.Database.OpenConnectionAsync(Token);

        context.Database.SetCommandTimeout(5);

        await using var command = session.CreateCommand();
        Assert.Equal(77, command.CommandTimeout);
    }

    // The feed checks both names before its first statement, so one database proves it.
    [Theory]
    [InlineData(" ", "v1")]
    [InlineData("ledger", "")]
    public async Task ActivationIdentity_WithABlankNameOrGeneration_IsRejected(
        string name,
        string generation
    )
    {
        string connection = await _harness.CreateAsync();
        await using var services = _harness.Services(connection);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _harness.Runner(services).ActivateAsync(name, generation, null, Token)
        );
    }

    // Keeps every command the connection creates, the driver's own BEGIN and COMMIT included.
    private sealed class RecordingConnection(string connectionString)
        : SqliteConnection(connectionString)
    {
        internal List<SqliteCommand> Commands { get; } = [];

        public override SqliteCommand CreateCommand()
        {
            var command = base.CreateCommand();
            Commands.Add(command);
            return command;
        }
    }

    private sealed class NoOutput : IProjection
    {
        public Task ApplyAsync(
            DbTransaction transaction,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        ) => Task.CompletedTask;
    }

    // Cancellation requested as the last read of an idle turn or a repeated activation ends is
    // thrown, not lost behind an ordinary outcome. The runner's check is the same on every
    // database; SQLite's statement hook makes the moment exact.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_AtTheLastReadOfAnIdleTurnOrRepeatedActivation_IsThrown(
        bool activation
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var services = _harness.Services(connection);
        Assert.Equal("Applied", await RunAsync(_harness.Runner(services), false, Token));
        Assert.Equal("Activated", await RunAsync(_harness.Runner(services), true, Token));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var read = new StatementEnd(
            activation ? "projection_active" : "feed_entries",
            cancellation.Cancel
        );
        await using (var observed = _harness.Services(connection, read))
        {
            var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                RunAsync(_harness.Runner(observed), activation, cancellation.Token)
            );
            Assert.Equal(cancellation.Token, thrown.CancellationToken);
        }

        Assert.Equal(1, read.Calls);
        Assert.Equal(
            activation ? "AlreadyActive" : "NoWork",
            await RunAsync(_harness.Runner(services), activation, Token)
        );

        static async Task<string> RunAsync(
            ProjectionRunner<Views> runner,
            bool activation,
            CancellationToken token
        ) =>
            activation
                ? (await runner.ActivateAsync("ledger", "v1", null, token)).Status.ToString()
                : (
                    await runner.ProjectNextAsync(Ledger(), LedgerProjection, Limits, token)
                ).Status.ToString();
    }

    // Calls back when SQLite finishes a statement that names the table.
    private sealed class StatementEnd(string table, Action ended) : DbConnectionInterceptor
    {
        internal int Calls { get; private set; }

        public override Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            SQLitePCL.raw.sqlite3_profile(
                ((SqliteConnection)connection).Handle,
                (SQLitePCL.strdelegate_profile)(
                    (_, statement, _) =>
                    {
                        if (!statement.Contains(table, StringComparison.Ordinal))
                            return;

                        Calls++;
                        ended();
                    }
                ),
                null
            );
            return Task.CompletedTask;
        }

        public override ValueTask<InterceptionResult> ConnectionClosingAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result
        )
        {
            // The driver pools the native connection.
            SQLitePCL.raw.sqlite3_profile(
                ((SqliteConnection)connection).Handle,
                (SQLitePCL.strdelegate_profile?)null,
                null
            );
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public void Source_OutsideTheFeedDatabase_IsRejectedOnScriptCreation()
    {
        var other = Sources("other");
        Assert.Throws<ArgumentException>("sources", () =>
            SqliteEventFeedSchema.CreateFeedSql(SqliteFeedHarness.FeedLocation, other)
        );
    }

    [Theory]
    [InlineData("ALTER TABLE ledger RENAME COLUMN payload TO body")]
    [InlineData(
        "CREATE TABLE swap(id TEXT NOT NULL, stream_id TEXT NOT NULL, version INTEGER NOT NULL, name TEXT NOT NULL, schema INTEGER NOT NULL, recorded_at TEXT NOT NULL, payload TEXT NOT NULL, PRIMARY KEY(id, version)); DROP TABLE ledger; ALTER TABLE swap RENAME TO ledger"
    )]
    [InlineData(
        "INSERT INTO ledger VALUES('not-a-uuid', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, '2026-01-01 00:00:00+00:00', '{}')"
    )]
    // SQLite's date functions also accept 'now' and a date alone; the feed accepts only an instant.
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, 'now', '{}')"
    )]
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, '2026-01-01', '{}')"
    )]
    // They also roll an impossible date or an hour of 24 over instead of refusing it.
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, '2026-02-30 01:02:03+00:00', '{}')"
    )]
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 1, 'ledger.adjusted', 1, '2026-01-01T24:30:00Z', '{}')"
    )]
    [InlineData(
        "INSERT INTO ledger VALUES('0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'F0E1D2C3-B4A5-4968-8776-655443322110', 2, 'ledger.adjusted', 1, '2026-01-01 00:00:00+00:00', '{}')"
    )]
    // A retained row's keys obey capture's limits: 512 bytes and one row per rendered event key.
    [InlineData(
        "INSERT INTO reviews VALUES('a', '0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', replace(hex(zeroblob(505)), '00', 'b'), 1, 'review.contributed', 1, '{}')"
    )]
    [InlineData(
        "INSERT INTO reviews VALUES('a', '0A1B2C3D-4E5F-4A6B-8C7D-9E0FA1B2C3D4', 'one', 1, 'review.contributed', 1, '{}'), ('a', '0a1b2c3d-4e5f-4a6b-8c7d-9e0fa1b2c3d4', 'two', 1, 'review.contributed', 1, '{}')"
    )]
    public async Task Source_WithAnUnsupportedShapeOrRows_IsRejectedOnInstallationLeavingNoFeed(
        string change
    )
    {
        string connection = await _harness.CreateAsync(install: false);
        await _harness.SqlAsync(connection, change);
        var refused = await Assert.ThrowsAsync<SqliteException>(() =>
            _harness.InstallAsync(connection)
        );
        Assert.Equal(RaisedByATrigger, refused.SqliteExtendedErrorCode);
        Assert.Null(
            await _harness.ScalarAsync(
                connection,
                "SELECT name FROM sqlite_schema WHERE name IN ('feed_head', 'feed_entries') OR type = 'trigger'"
            )
        );
    }
}
