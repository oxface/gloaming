using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// The PostgreSQL feed's stronger contract: one position per committed source transaction,
// publication in commit order behind the head row lock, transaction-snapshot reads, advisory
// turn locks and commands that inherit the connection string's timeout.
public sealed class FeedTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);
    private readonly PostgresFeedHarness harness = new(postgres);

    [Fact]
    public async Task TransactionRows_FromTwoSources_ShareOnePositionInSourceStreamAndVersionOrder()
    {
        string connection = await harness.CreateAsync(install: false);
        await harness.LedgerAsync(connection, 1, 10);
        await harness.InstallAsync(connection);
        await using (var session = await harness.OpenAsync(connection))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            await harness.ReviewAsync(transaction, "tenant", "same", 1);
            await harness.LedgerAsync(transaction, 2, 5);
            await harness.ReviewAsync(transaction, "Tenant", "same", 1);
            await harness.LedgerAsync(transaction, 3, 7);
            await transaction.CommitAsync(Token);
        }

        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal(
            [
                $"1 ledger {StreamId} 1",
                $"2 ledger {StreamId} 2",
                $"2 ledger {StreamId} 3",
                "2 reviews Tenant,same 1",
                "2 reviews tenant,same 1",
            ],
            page.Events.Select(Trace)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondWriter_WhileTheFirstHoldsTheFeedHead_WaitsUntilItCommitsOrRollsBack(
        bool rollback
    )
    {
        string connection = await harness.CreateAsync();
        await using var first = (NpgsqlConnection)await harness.OpenAsync(connection);
        await using var second = (NpgsqlConnection)await harness.OpenAsync(connection);
        await using var firstTransaction = await first.BeginTransactionAsync(Token);
        await using var secondTransaction = await second.BeginTransactionAsync(Token);
        await harness.LedgerAsync(firstTransaction, 1, 10);
        var pending = harness.LedgerAsync(secondTransaction, 2, 5);
        await WaitBlockedAsync(connection, second.ProcessID, Token);
        var before = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Empty(before.Events);
        Assert.Equal(1, before.ObservedHead);
        if (rollback)
            await firstTransaction.RollbackAsync(Token);
        else
            await firstTransaction.CommitAsync(Token);

        // A rolled-back first writer leaves the second's version 2 without a version 1; the
        // PostgreSQL feed captures what commits and leaves stream order to the source.
        await pending;
        await secondTransaction.CommitAsync(Token);
        var after = await harness.ReadAsync(connection, before.Next, Limits);
        Assert.Equal(rollback ? [2L] : [1L, 2L], after.Events.Select(x => x.Version));
        Assert.Equal(rollback ? [2L] : [2L, 3L], after.Events.Select(x => x.Position));
    }

    [Fact]
    public async Task OlderTransaction_AppendingAfterANewerStreamCommit_GetsTheLaterPosition()
    {
        string connection = await harness.CreateAsync();
        await harness.SqlAsync(connection, "CREATE TABLE app.unrelated(id integer PRIMARY KEY)");
        await using var older = await harness.OpenAsync(connection);
        await using var transaction = await older.BeginTransactionAsync(Token);
        await using (var unrelated = older.CreateCommand())
        {
            unrelated.Transaction = transaction;
            unrelated.CommandText = "INSERT INTO app.unrelated VALUES(1)";
            await unrelated.ExecuteNonQueryAsync(Token);
        }

        await harness.LedgerAsync(connection, 1, 10);
        await using (var observe = older.CreateCommand())
        {
            observe.Transaction = transaction;
            observe.CommandText = "SELECT max(version) FROM app.ledger";
            Assert.Equal(1L, await observe.ExecuteScalarAsync(Token));
        }

        await harness.LedgerAsync(transaction, 2, 5);
        await transaction.CommitAsync(Token);
        var page = await harness.ReadAsync(connection, harness.Start, Limits);
        Assert.Equal([1L, 2L], page.Events.Select(x => x.Version));
        Assert.Equal([2L, 3L], page.Events.Select(x => x.Position));
    }

    // A logical restore can leave a stored transaction ID that a new writer then receives. Its rows
    // join a position that a fence reader has passed. The README's restore statement then runs
    // against the installed schema and capture continues at a new position.
    [Fact]
    public async Task CursorAtTheHead_WithAnAliasedTransactionId_MissesOnlyRowsBeforeTheRestoreStatement()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        var fence = (await harness.ReadAsync(connection, harness.Start, Limits)).Next;

        await using (var session = await harness.OpenAsync(connection))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            await using (var alias = session.CreateCommand())
            {
                alias.Transaction = transaction;
                alias.CommandText =
                    "UPDATE feed.feed_head SET last_transaction = pg_catalog.pg_current_xact_id() WHERE singleton";
                await alias.ExecuteNonQueryAsync(Token);
            }

            await harness.LedgerAsync(transaction, 2, 5);
            await transaction.CommitAsync(Token);
        }

        Assert.Empty((await harness.ReadAsync(connection, fence, Limits)).Events);
        Assert.Equal(
            [2L, 2L],
            (await harness.ReadAsync(connection, harness.Start, Limits)).Events.Select(x =>
                x.Position
            )
        );

        await harness.SqlAsync(
            connection,
            """
            UPDATE "feed".feed_head SET last_transaction = pg_catalog.pg_current_xact_id() WHERE singleton;
            """
        );
        await harness.LedgerAsync(connection, 3, 1);
        var resumed = Assert.Single((await harness.ReadAsync(connection, fence, Limits)).Events);
        Assert.Equal((3L, 3L), (resumed.Position, resumed.Version));
    }

    // One transaction's rows may be inserted in any order; pages resume inside the position.
    [Fact]
    public async Task OnePosition_FilledOutOfVersionOrder_IsPagedInVersionOrder()
    {
        string connection = await harness.CreateAsync();
        await using (var session = await harness.OpenAsync(connection))
        await using (var transaction = await session.BeginTransactionAsync(Token))
        {
            for (int i = 5; i >= 1; i--)
                await harness.LedgerAsync(transaction, i, i);

            await transaction.CommitAsync(Token);
        }

        var observed = new List<long>();
        var cursor = harness.Start;
        FeedPage page;
        do
        {
            page = await harness.ReadAsync(
                connection,
                FeedCursor.Parse(cursor.Value),
                new(2, 1024 * 1024)
            );
            Assert.InRange(page.Events.Count, 1, 2);
            Assert.All(page.Events, item => Assert.Equal(2, item.Position));
            observed.AddRange(page.Events.Select(x => x.Version));
            cursor = page.Next;
        } while (page.HasMore);

        Assert.Equal([1L, 2L, 3L, 4L, 5L], observed);
    }

    // Pages of one event deliver the same sequence as one page holding everything: positions in
    // commit order, each baseline row at its own position, and one transaction's rows by source,
    // stream key and version, also when the plan reads heap rows in insertion order.
    [Fact]
    public async Task FeedOrder_ForOneEventPagesWithoutIndexScans_MatchesTheFullPageRead()
    {
        const string a = "00000000-0000-0000-0000-0000000000a1";
        const string b = "00000000-0000-0000-0000-0000000000b1";
        string connection = await harness.CreateAsync(install: false);
        await harness.SqlAsync(
            connection,
            $"""
            {TraceLedger(b, 1)}; {TraceLedger(a, 2)}; {TraceLedger(a, 1)};
            {TraceReview("tenant", "r1", 1)}; {TraceReview("Tenant", "r1", 1)};
            """
        );
        await harness.InstallAsync(connection);
        await harness.SqlAsync(
            connection,
            $"""
            BEGIN;
            {TraceReview("tenant", "r1", 2)}; {TraceLedger(b, 2)};
            {TraceReview("Tenant", "r2", 1)}; {TraceLedger(a, 3)};
            COMMIT;
            """
        );
        await harness.SqlAsync(connection, TraceLedger(a, 4));
        await harness.SqlAsync(
            connection,
            $"BEGIN; {TraceReview("tenant", "r1", 3)}; {TraceLedger(b, 3)}; COMMIT;"
        );
        string[] expected =
        [
            $"1 ledger {a} 1",
            $"2 ledger {a} 2",
            $"3 ledger {b} 1",
            "4 reviews Tenant,r1 1",
            "5 reviews tenant,r1 1",
            $"6 ledger {a} 3",
            $"6 ledger {b} 2",
            "6 reviews Tenant,r2 1",
            "6 reviews tenant,r1 2",
            $"7 ledger {a} 4",
            $"8 ledger {b} 3",
            "8 reviews tenant,r1 3",
        ];
        Assert.Equal(
            expected,
            (
                await harness.ReadAsync(connection, harness.Start, new(4096, 1024 * 1024))
            ).Events.Select(Trace)
        );

        // Without index paths the plan sorts heap rows, which lie in insertion order, so only the
        // statement's own ORDER BY can put one position's rows in feed order.
        string sequential = new NpgsqlConnectionStringBuilder(connection)
        {
            Options =
                "-c enable_indexscan=off -c enable_indexonlyscan=off -c enable_bitmapscan=off",
        }.ConnectionString;
        var paged = new List<string>();
        var cursor = harness.Start;
        FeedPage page;
        do
        {
            page = await harness.ReadAsync(sequential, cursor, new(1, 1024 * 1024));
            paged.AddRange(page.Events.Select(Trace));
            cursor = page.Next;
        } while (page.HasMore);

        Assert.Equal(expected, paged);
    }

    private static string TraceLedger(string stream, long version) =>
        $"INSERT INTO app.ledger VALUES(gen_random_uuid(), '{stream}', {version}, 'ledger.adjusted', 1, now(), '{{\"amount\":1}}')";

    private static string TraceReview(string tenant, string review, long version) =>
        $"INSERT INTO app.reviews VALUES('{tenant}', gen_random_uuid(), '{review}', {version}, 'review.contributed', 1, '{{}}')";

    private static string Trace(FeedEvent item) =>
        string.Join(
            ' ',
            item.Position,
            item.Source,
            string.Join(',', item.StreamKey.EnumerateArray().Select(key => key.GetString())),
            item.Version
        );

    // The byte budget counts the envelope's UTF-8 bytes whatever the server encoding.
    [Fact]
    public async Task EnvelopeBytes_OnALatin1Database_AreCountedInUtf8()
    {
        // Only the test's own constants and generated database name are interpolated.
        var builder = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync(Token));
        string database = $"{builder.Database}_latin1";
        await harness.SqlAsync(
            builder.ConnectionString,
            $"CREATE DATABASE \"{database}\" ENCODING 'LATIN1' LOCALE 'C' TEMPLATE template0"
        );
        builder.Database = database;
        string connection = builder.ConnectionString;
        await harness.SqlAsync(connection, PostgresSchema);
        await harness.InstallAsync(connection);
        // 'é' is one LATIN1 byte and two UTF-8 bytes.
        await harness.ReviewAsync(
            connection,
            "tenant",
            "text",
            1,
            $$"""{"note":"{{new string('é', 100)}}"}"""
        );

        await using var session = await harness.OpenAsync(connection);
        await using var query = session.CreateCommand();
        query.CommandText =
            "SELECT current_setting('server_encoding'), envelope::text, octet_length(envelope::text), envelope_bytes FROM feed.feed_entries";
        await using var reader = await query.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        Assert.Equal("LATIN1", reader.GetString(0));
        long utf8 = System.Text.Encoding.UTF8.GetByteCount(reader.GetString(1));
        Assert.Equal(utf8 - 100, reader.GetInt32(2));
        Assert.Equal(utf8, reader.GetInt64(3));
    }

    [Fact]
    public async Task ConcurrentTurn_OfTheSameGeneration_IsBusyWhileOtherGenerationsAndWritersProceed()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = harness.Services(connection);
        var runner = harness.Runner(services);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = new Inline(
            async (_, _, _, token) =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(token);
            }
        );
        var first = runner.ProjectNextAsync(Ledger(), holding, Limits, Token);
        try
        {
            await entered.Task.WaitAsync(Token);
            var busy = await runner.ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
            Assert.Equal(ProjectionTurnStatus.Busy, busy.Status);
            // Another generation has its own lock, and source writers are not excluded.
            Assert.Equal(
                ProjectionTurnStatus.Applied,
                (
                    await runner.ProjectNextAsync(Ledger("v2"), LedgerProjection, Limits, Token)
                ).Status
            );
            await harness.LedgerAsync(connection, 2, 5);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(ProjectionTurnStatus.Applied, (await first).Status);
    }

    [Fact]
    public async Task RetainedSource_OnTruncate_IsRejected()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await Assert.ThrowsAsync<PostgresException>(() =>
            harness.SqlAsync(connection, "TRUNCATE app.ledger")
        );
    }

    // Feed commands set no timeout of their own: they inherit the connection string's Command
    // Timeout (30 s by default), not EF's, here 1 s (ADR 0050's ADO.NET convention).
    [Fact]
    public async Task FeedCommand_BlockedPastTheEfCommandTimeout_IsNotCancelledByIt()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var services = new ServiceCollection()
            .AddDbContext<Views>(options =>
                options.UseNpgsql(connection, npgsql => npgsql.CommandTimeout(1))
            )
            .BuildServiceProvider();
        await using var holder = await harness.OpenAsync(connection);
        await using var transaction = await holder.BeginTransactionAsync(Token);
        await using (var exclusive = holder.CreateCommand())
        {
            exclusive.Transaction = transaction;
            exclusive.CommandText = "LOCK TABLE feed.feed_head";
            await exclusive.ExecuteNonQueryAsync(Token);
        }

        var turn = harness
            .Runner(services)
            .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        await WaitLockedAsync(connection, Token);
        await Task.Delay(TimeSpan.FromSeconds(2), Token);
        await transaction.CommitAsync(Token);

        Assert.Equal(ProjectionTurnStatus.Applied, (await turn).Status);
    }

    // Npgsql's tracing hands each command it executes on this data source to the callback, so the
    // timeout is observed without waiting for one. No command here is the test's own.
    [Fact]
    public async Task FeedCommand_InATurnActivationOrRead_HasTheConnectionStringsCommandTimeout()
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        var timeouts = new ConcurrentQueue<int>();
        var builder = new NpgsqlDataSourceBuilder(
            new NpgsqlConnectionStringBuilder(connection) { CommandTimeout = 77 }.ConnectionString
        );
        builder.ConfigureTracing(tracing =>
            tracing.ConfigureCommandEnrichmentCallback(
                (_, command) => timeouts.Enqueue(command.CommandTimeout)
            )
        );
        await using var source = builder.Build();
        using var listener = new ActivityListener
        {
            ShouldListenTo = activities => activities.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        await using var session = await source.OpenConnectionAsync(Token);
        await using (
            var transaction = await session.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                Token
            )
        )
        {
            var turn = await harness.Feed.ProjectNextAsync(
                transaction,
                Ledger(),
                new NoOutput(),
                Limits,
                Token
            );
            Assert.Equal(ProjectionTurnStatus.Applied, turn.Status);
            var activation = await harness.Feed.ActivateAsync(
                transaction,
                "ledger",
                "v1",
                null,
                Token
            );
            Assert.Equal(ActivationStatus.Activated, activation.Status);
            await transaction.CommitAsync(Token);
        }

        await harness.Feed.ReadAsync(session, null, harness.Start, Limits, Token);

        Assert.Equal([77], timeouts.Distinct());
    }

    // A turn or activation needs PostgreSQL's ReadCommitted snapshot per statement.
    [Fact]
    public async Task Turn_InARepeatableReadTransaction_IsRejected()
    {
        string connection = await harness.CreateAsync();
        await using var session = await harness.OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead,
            Token
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Feed.ProjectNextAsync(transaction, Ledger(), new NoOutput(), Limits, Token)
        );
    }

    [Fact]
    public async Task Activation_InARepeatableReadTransaction_IsRejected()
    {
        string connection = await harness.CreateAsync();
        await using var session = await harness.OpenAsync(connection);
        // The candidate has a checkpoint, so only the isolation level stands in the way.
        await using (
            var turn = await session.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                Token
            )
        )
        {
            var first = await harness.Feed.ProjectNextAsync(
                turn,
                Ledger(),
                new NoOutput(),
                Limits,
                Token
            );
            Assert.Equal(ProjectionTurnStatus.Applied, first.Status);
            await turn.CommitAsync(Token);
        }

        await using var transaction = await session.BeginTransactionAsync(
            System.Data.IsolationLevel.RepeatableRead,
            Token
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Feed.ActivateAsync(transaction, "ledger", "v1", null, Token)
        );
    }

    // A read or turn on a transaction that inserted a source row would return that row's
    // uncommitted capture, so both refuse it (ES-02). A transaction with a transaction ID but no
    // capture, here from an output write, reads and turns normally.
    [Fact]
    public async Task ReadAndTurn_OnATransactionThatWrote_AreRejectedOnlyIfItCapturedRows()
    {
        const string refused = "The read's transaction captured feed rows it has not committed.";
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var session = await harness.OpenAsync(connection);
        await using (
            var transaction = await session.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                Token
            )
        )
        {
            await harness.LedgerAsync(transaction, 2, 5);
            var read = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.Feed.ReadAsync(session, transaction, harness.Start, Limits, Token)
            );
            Assert.Equal(refused, read.Message);
            var turn = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.Feed.ProjectNextAsync(transaction, Ledger(), new NoOutput(), Limits, Token)
            );
            Assert.Equal(refused, turn.Message);
            await transaction.RollbackAsync(Token);
        }

        await using (
            var transaction = await session.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                Token
            )
        )
        {
            await using (var output = session.CreateCommand())
            {
                output.Transaction = transaction;
                output.CommandText = """
                    INSERT INTO app.ledger_view(generation, id, amount) VALUES('other', gen_random_uuid(), 0);
                    SELECT pg_catalog.pg_current_xact_id_if_assigned() IS NOT NULL
                    """;
                Assert.Equal(true, await output.ExecuteScalarAsync(Token));
            }

            var page = await harness.Feed.ReadAsync(
                session,
                transaction,
                harness.Start,
                Limits,
                Token
            );
            Assert.Equal([1L], page.Events.Select(x => x.Version));
            var turn = await harness.Feed.ProjectNextAsync(
                transaction,
                Ledger(),
                new NoOutput(),
                Limits,
                Token
            );
            Assert.Equal(ProjectionTurnStatus.Applied, turn.Status);
            Assert.Equal([1L], turn.Page!.Events.Select(x => x.Version));
            await transaction.RollbackAsync(Token);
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

    // The documented limit of a direct turn's ended-transaction check on Npgsql, which keeps an
    // ended transaction's connection and returns the same object for the connection's next
    // transaction: a commit or rollback fails the checkpoint statement in the driver, and a commit
    // followed by a new transaction goes undetected.
    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("commit and begin")]
    public async Task NpgsqlTurn_WhoseReducerEndsItsTransaction_FailsOnlyIfNoNewOneIsBegun(
        string ending
    )
    {
        string connection = await harness.CreateAsync();
        await harness.LedgerAsync(connection, 1, 10);
        await using var session = await harness.OpenAsync(connection);
        await using var transaction = await session.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            Token
        );
        var reducer = new EndsTransaction(session, ending);
        if (ending != "commit and begin")
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                harness.Feed.ProjectNextAsync(transaction, Ledger(), reducer, Limits, Token)
            );
            Assert.Equal("Transaction is already completed", error.Message);
            return;
        }

        var turn = await harness.Feed.ProjectNextAsync(
            transaction,
            Ledger(),
            reducer,
            Limits,
            Token
        );
        Assert.Equal(ProjectionTurnStatus.Applied, turn.Status);
        Assert.Same(transaction, reducer.Began);
        await transaction.CommitAsync(Token);
    }

    private sealed class EndsTransaction(DbConnection session, string ending) : IProjection
    {
        public DbTransaction? Began { get; private set; }

        public async Task ApplyAsync(
            DbTransaction transaction,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            if (ending == "rollback")
                await transaction.RollbackAsync(cancellationToken);
            else
                await transaction.CommitAsync(cancellationToken);

            if (ending == "commit and begin")
                Began = await session.BeginTransactionAsync(
                    System.Data.IsolationLevel.ReadCommitted,
                    cancellationToken
                );
        }
    }

    // Waits until a session of this test's database waits for a lock.
    private static async Task WaitLockedAsync(string connection, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(deadline.Token);
        await using var query = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock')",
            observer
        );
        while (!(bool)(await query.ExecuteScalarAsync(deadline.Token))!)
            await Task.Delay(20, deadline.Token);
    }

    internal static async Task WaitBlockedAsync(string connection, int pid, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(deadline.Token);
        while (true)
        {
            await using var query = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid = @pid AND wait_event_type = 'Lock')",
                observer
            );
            query.Parameters.AddWithValue("pid", pid);
            if ((bool)(await query.ExecuteScalarAsync(deadline.Token))!)
                return;

            await Task.Delay(20, deadline.Token);
        }
    }
}
