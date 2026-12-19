using Gloaming.EventSourcing.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

public sealed class FeedTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);

    [Fact]
    public void InstallationRejectsAnEmptyOrDuplicatedSourceSelection() =>
        Assert.All(new EventFeedSource[][] { [], [Sources[0], Sources[0]] }, selection =>
            Assert.Equal(
                "Select one to 32 distinct source names and tables.",
                Assert
                    .Throws<ArgumentException>(() =>
                        EventFeedInstallation.Create(Location, selection)
                    )
                    .Message
            )
        );

    [Theory]
    [InlineData(63, true)]
    [InlineData(64, true)]
    [InlineData(65, false)]
    [InlineData(128, false)]
    public async Task PayloadDepthAgreesWithBoundedWholeRowCapture(int depth, bool accepted)
    {
        string connection = await SetupAsync();
        string payload = new string('[', depth) + "1" + new string(']', depth);
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using (
            var insert = new NpgsqlCommand(
                "INSERT INTO app.reviews VALUES ('tenant', '00000000-0000-0000-0000-000000000091', 'deep', 1, 'review.contributed', 1, @payload::jsonb)",
                session
            )
        )
        {
            insert.Parameters.AddWithValue("payload", payload);
            await insert.ExecuteNonQueryAsync(Token);
        }

        await using var services = Services(connection);
        var feed = Feed(services);
        if (!accepted)
        {
            await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() =>
                feed.ReadAsync(FeedCursor.Start(Location.FeedId), Limits, Token)
            );
            return;
        }

        var page = await feed.ReadAsync(FeedCursor.Start(Location.FeedId), Limits, Token);
        var item = Assert.Single(page.Events);
        var retained = item.Envelope.GetProperty("payload");
        for (int index = 0; index < depth; index++)
            retained = Assert.Single(retained.EnumerateArray());

        Assert.Equal(1, retained.GetInt32());
        Assert.False(page.HasMore);
        Assert.Empty((await feed.ReadAsync(page.Next, Limits, Token)).Events);
    }

    [Fact]
    public async Task PopulatedBaselineAndMultiSourceTransactionsUseCompleteKeysAndStreamOrder()
    {
        string connection = await SetupAsync(install: false);
        await LedgerAsync(connection, 1, 10, Token);
        await InstallAsync(connection, Token);
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var transaction = await session.BeginTransactionAsync(Token);
        await LedgerAsync(session, transaction, 3, 7, Token);
        await LedgerAsync(session, transaction, 2, 5, Token);
        await using (
            var reviews = new NpgsqlCommand(
                """
                INSERT INTO app.reviews VALUES
                    ('Tenant', '00000000-0000-0000-0000-000000000091', 'same', 1, 'review.contributed', 1, '{}'),
                    ('tenant', '00000000-0000-0000-0000-000000000091', 'same', 1, 'review.contributed', 1, '{}')
                """,
                session,
                transaction
            )
        )
            await reviews.ExecuteNonQueryAsync(Token);

        await transaction.CommitAsync(Token);
        await using var services = Services(connection);
        var feed = Feed(services);
        var page = await feed.ReadAsync(FeedCursor.Start(Location.FeedId), Limits, Token);
        Assert.Equal(
            [1L, 2L, 3L],
            page.Events.Where(x => x.Source == "ledger").Select(x => x.Version)
        );
        Assert.Equal(
            ["Tenant", "tenant"],
            page.Events.Where(x => x.Source == "reviews").Select(x => x.StreamKey[0].GetString())
        );
        Assert.Equal([1L, 2L, 2L, 2L, 2L], page.Events.Select(x => x.Position));
        Assert.Equal(
            10,
            page.Events[0].Envelope.GetProperty("payload").GetProperty("amount").GetInt32()
        );
        Assert.False(page.HasMore);
        Assert.Empty(
            (await feed.ReadAsync(FeedCursor.Parse(page.Next.Value), Limits, Token)).Events
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldFirstWriterBlocksLaterPublicationUntilCommitOrRollback(bool rollback)
    {
        string connection = await SetupAsync();
        await using var first = new NpgsqlConnection(connection);
        await using var second = new NpgsqlConnection(connection);
        await first.OpenAsync(Token);
        await second.OpenAsync(Token);
        await using var firstTransaction = await first.BeginTransactionAsync(Token);
        await using var secondTransaction = await second.BeginTransactionAsync(Token);
        await LedgerAsync(first, firstTransaction, 1, 10, Token);
        var pending = LedgerAsync(second, secondTransaction, 2, 5, Token);
        await WaitBlockedAsync(connection, second.ProcessID, Token);
        await using var services = Services(connection);
        var feed = Feed(services);
        var before = await feed.ReadAsync(FeedCursor.Start(Location.FeedId), Limits, Token);
        Assert.Empty(before.Events);
        Assert.Equal(1, before.ObservedHead);
        if (rollback)
            await firstTransaction.RollbackAsync(Token);
        else
            await firstTransaction.CommitAsync(Token);

        await pending;
        await secondTransaction.CommitAsync(Token);
        var after = await feed.ReadAsync(before.Next, Limits, Token);
        Assert.Equal(rollback ? [2L] : [1L, 2L], after.Events.Select(x => x.Version));
        Assert.Equal(rollback ? [2L] : [2L, 3L], after.Events.Select(x => x.Position));
    }

    [Fact]
    public async Task OlderTransactionWithUnrelatedWriteCanAppendAfterNewerStreamCommit()
    {
        string connection = await SetupAsync();
        await SqlAsync(connection, "CREATE TABLE app.unrelated(id integer PRIMARY KEY)", Token);
        await using var older = new NpgsqlConnection(connection);
        await older.OpenAsync(Token);
        await using var transaction = await older.BeginTransactionAsync(Token);
        await using (
            var unrelated = new NpgsqlCommand(
                "INSERT INTO app.unrelated VALUES(1)",
                older,
                transaction
            )
        )
            await unrelated.ExecuteNonQueryAsync(Token);

        await LedgerAsync(connection, 1, 10, Token);
        await using (
            var observe = new NpgsqlCommand(
                "SELECT max(version) FROM app.ledger",
                older,
                transaction
            )
        )
            Assert.Equal(1L, await observe.ExecuteScalarAsync(Token));

        await LedgerAsync(older, transaction, 2, 5, Token);
        await transaction.CommitAsync(Token);
        await using var services = Services(connection);
        var page = await Feed(services).ReadAsync(FeedCursor.Start(Location.FeedId), Limits, Token);
        Assert.Equal([1L, 2L], page.Events.Select(x => x.Version));
        Assert.Equal([2L, 3L], page.Events.Select(x => x.Position));
    }

    [Fact]
    public async Task RollbackBeforeAndAfterFirstCapturePreservesAtomicHeadAndRows()
    {
        string connection = await SetupAsync();
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var transaction = await session.BeginTransactionAsync(Token);
        await transaction.SaveAsync("before", Token);
        await LedgerAsync(session, transaction, 1, 999, Token);
        await transaction.RollbackAsync("before", Token);
        await LedgerAsync(session, transaction, 1, 10, Token);
        await transaction.SaveAsync("after", Token);
        await LedgerAsync(session, transaction, 2, 999, Token);
        await transaction.RollbackAsync("after", Token);
        await LedgerAsync(session, transaction, 2, 5, Token);
        await transaction.CommitAsync(Token);
        await using var services = Services(connection);
        var page = await Feed(services).ReadAsync(FeedCursor.Start(Location.FeedId), Limits, Token);
        Assert.Equal(
            [10, 5],
            page.Events.Select(x =>
                x.Envelope.GetProperty("payload").GetProperty("amount").GetInt32()
            )
        );
        Assert.All(page.Events, x => Assert.Equal(2, x.Position));
    }

    // A logical restore can leave a stored transaction ID that a new writer then receives. Its rows
    // join a position that a fence reader has passed. The README's restore statement then runs
    // against the installed schema and capture continues at a new position.
    [Fact]
    public async Task AnAliasedHeadTransactionIdHidesItsRowsFromAFenceReader()
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await using var services = Services(connection);
        var feed = Feed(services);
        var fence = (await feed.ReadAsync(FeedCursor.Start(Location.FeedId), Limits, Token)).Next;

        await using (var session = new NpgsqlConnection(connection))
        {
            await session.OpenAsync(Token);
            await using var transaction = await session.BeginTransactionAsync(Token);
            await using (
                var alias = new NpgsqlCommand(
                    "UPDATE feed.feed_head SET last_transaction = pg_catalog.pg_current_xact_id() WHERE singleton",
                    session,
                    transaction
                )
            )
                await alias.ExecuteNonQueryAsync(Token);

            await LedgerAsync(session, transaction, 2, 5, Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Empty((await feed.ReadAsync(fence, Limits, Token)).Events);
        Assert.Equal(
            [2L, 2L],
            (await feed.ReadAsync(FeedCursor.Start(Location.FeedId), Limits, Token)).Events.Select(
                x => x.Position
            )
        );

        await SqlAsync(
            connection,
            """
            UPDATE "feed".feed_head SET last_transaction = pg_catalog.pg_current_xact_id() WHERE singleton;
            """,
            Token
        );
        await LedgerAsync(connection, 3, 1, Token);
        var resumed = Assert.Single((await feed.ReadAsync(fence, Limits, Token)).Events);
        Assert.Equal((3L, 3L), (resumed.Position, resumed.Version));
    }

    [Fact]
    public async Task BoundedPagesResumeInsideOneTransactionAndRejectOversizedFirstEvent()
    {
        string connection = await SetupAsync();
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var transaction = await session.BeginTransactionAsync(Token);
        for (int i = 5; i >= 1; i--)
            await LedgerAsync(session, transaction, i, i, Token);

        await transaction.CommitAsync(Token);
        await using var services = Services(connection);
        var feed = Feed(services);
        var cursor = FeedCursor.Start(Location.FeedId);
        var tooLarge = await Assert.ThrowsAsync<FeedEventTooLargeException>(() =>
            feed.ReadAsync(cursor, new(2, 1), Token)
        );
        Assert.Equal("ledger", tooLarge.SourceName);
        Assert.Equal(
            $"Feed event at position {tooLarge.Position} in ledger requires {tooLarge.Bytes} JSON bytes.",
            tooLarge.Message
        );
        var observed = new List<long>();
        FeedPage page;
        do
        {
            page = await feed.ReadAsync(FeedCursor.Parse(cursor.Value), new(2, 1024 * 1024), Token);
            Assert.InRange(page.Events.Count, 1, 2);
            observed.AddRange(page.Events.Select(x => x.Version));
            cursor = page.Next;
        } while (page.HasMore);

        Assert.Equal([1L, 2L, 3L, 4L, 5L], observed);
        Assert.Empty((await feed.ReadAsync(cursor, Limits, Token)).Events);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            feed.ReadAsync(FeedCursor.Start(Guid.NewGuid()), Limits, Token)
        );
    }

    // Pages of one event resume inside the baseline and inside one multi-source transaction whose
    // inserts ran in another order, with later commits arriving between reads. They deliver the
    // same sequence as one page holding everything: positions in commit order, each baseline row
    // at its own position, and one transaction's rows by source, stream key and version.
    [Fact]
    public async Task PageSizeDoesNotChangeTheDeliveredSequence()
    {
        const string a = "00000000-0000-0000-0000-0000000000a1";
        const string b = "00000000-0000-0000-0000-0000000000b1";
        string connection = await SetupAsync(install: false);
        await SqlAsync(
            connection,
            $"""
            {TraceLedger(b, 1)}; {TraceLedger(a, 2)}; {TraceLedger(a, 1)};
            {TraceReview("tenant", "r1", 1)}; {TraceReview("Tenant", "r1", 1)};
            """,
            Token
        );
        await InstallAsync(connection, Token);
        await SqlAsync(
            connection,
            $"""
            BEGIN;
            {TraceReview("tenant", "r1", 2)}; {TraceLedger(b, 2)};
            {TraceReview("Tenant", "r2", 1)}; {TraceLedger(a, 3)};
            COMMIT;
            """,
            Token
        );
        await using var services = Services(connection);
        var feed = Feed(services);
        var paged = new List<string>();
        var cursor = FeedCursor.Start(Location.FeedId);
        FeedPage page;
        for (int turn = 0; ; turn++)
        {
            if (turn == 3)
                await SqlAsync(connection, TraceLedger(a, 4), Token);
            else if (turn == 7)
                await SqlAsync(
                    connection,
                    $"BEGIN; {TraceReview("tenant", "r1", 3)}; {TraceLedger(b, 3)}; COMMIT;",
                    Token
                );

            page = await feed.ReadAsync(cursor, new(1, 1024 * 1024), Token);
            if (page.Events.Count == 0 && turn > 7)
                break;

            Assert.InRange(page.Events.Count, 0, 1);
            paged.AddRange(page.Events.Select(Trace));
            cursor = page.Next;
        }

        page = await feed.ReadAsync(
            FeedCursor.Start(Location.FeedId),
            new(4096, 1024 * 1024),
            Token
        );
        Assert.False(page.HasMore);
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
        Assert.Equal(expected, paged);
        Assert.Equal(expected, page.Events.Select(Trace));

        // Without index paths the plan sorts heap rows, which lie in insertion order, so only the
        // statement's own ORDER BY can put one position's rows in feed order.
        string sequential = new NpgsqlConnectionStringBuilder(connection)
        {
            Options =
                "-c enable_indexscan=off -c enable_indexonlyscan=off -c enable_bitmapscan=off",
        }.ConnectionString;
        await using var unindexed = Services(sequential);
        paged.Clear();
        cursor = FeedCursor.Start(Location.FeedId);
        do
        {
            page = await Feed(unindexed).ReadAsync(cursor, new(1, 1024 * 1024), Token);
            paged.AddRange(page.Events.Select(Trace));
            cursor = page.Next;
        } while (page.HasMore);

        Assert.Equal(expected, paged);
    }

    // A generation abandoned after a partial backfill keeps its rows under its own name; a fresh
    // generation backfills from Start, and a reader that joins the active pointer sees only it.
    [Fact]
    public async Task AnAbandonedPartialBackfillLeavesNoRowsInAFreshActiveGeneration()
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await LedgerAsync(connection, 2, 5, Token);
        await LedgerAsync(connection, 3, 7, Token);
        await using var services = Services(connection);
        var feed = Feed(services);
        Assert.Equal(
            ProjectionStatus.Applied,
            (await feed.ProjectNextAsync(Ledger("abandoned"), new(1, 1024 * 1024), Token)).Status
        );
        ProjectionStatus status;
        do status = (
            await feed.ProjectNextAsync(Ledger("next"), new(1, 1024 * 1024), Token)
        ).Status;
        while (status == ProjectionStatus.Applied);

        Assert.Equal(ProjectionStatus.NoWork, status);
        Assert.Equal(
            ProjectionStatus.Activated,
            (await feed.ActivateAsync("ledger", "next", null, Token)).Status
        );
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var active = new NpgsqlCommand(
            "SELECT v.generation || ':' || v.amount FROM app.ledger_view v JOIN feed.projection_active a ON a.name = 'ledger' AND a.generation = v.generation",
            session
        );
        await using (var reader = await active.ExecuteReaderAsync(Token))
        {
            Assert.True(await reader.ReadAsync(Token));
            Assert.Equal("next:22", reader.GetString(0));
            Assert.False(await reader.ReadAsync(Token));
        }

        await using var abandoned = new NpgsqlCommand(
            "SELECT amount FROM app.ledger_view WHERE generation = 'abandoned'",
            session
        );
        Assert.Equal(10, await abandoned.ExecuteScalarAsync(Token));
    }

    private static string TraceLedger(string stream, long version) =>
        $"INSERT INTO app.ledger VALUES(gen_random_uuid(), '{stream}', {version}, 'ledger.adjusted', 1, '{{\"amount\":1}}')";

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

    [Theory]
    [InlineData("UTF8")]
    [InlineData("LATIN1")]
    public async Task PageByteBudgetCountsUtf8EnvelopeBytesOnEveryServerEncoding(string encoding)
    {
        string connection = await SetupAsync(encoding);
        // 'é' is one LATIN1 byte and two UTF-8 bytes.
        string payload = $$"""{"note":"{{new string('é', 100)}}"}""";
        for (int version = 1; version <= 2; version++)
            await SqlAsync(
                connection,
                $"INSERT INTO app.reviews VALUES ('tenant', gen_random_uuid(), 'text', {version}, 'review.contributed', 1, '{payload}')",
                Token
            );

        var utf8 = new List<long>();
        var server = new List<long>();
        await using (var session = new NpgsqlConnection(connection))
        {
            await session.OpenAsync(Token);
            await using var query = new NpgsqlCommand(
                "SELECT current_setting('server_encoding'), envelope::text, octet_length(envelope::text) FROM feed.feed_entries ORDER BY position",
                session
            );
            await using var reader = await query.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token))
            {
                Assert.Equal(encoding, reader.GetString(0));
                utf8.Add(System.Text.Encoding.UTF8.GetByteCount(reader.GetString(1)));
                server.Add(reader.GetInt32(2));
            }
        }

        Assert.Equal(2, utf8.Count);
        Assert.Equal(encoding == "LATIN1" ? [utf8[0] - 100, utf8[1] - 100] : utf8, server);
        await using var services = Services(connection);
        var feed = Feed(services);
        var start = FeedCursor.Start(Location.FeedId);
        var tooLarge = await Assert.ThrowsAsync<FeedEventTooLargeException>(() =>
            feed.ReadAsync(start, new(32, utf8[0] - 1), Token)
        );
        Assert.Equal(utf8[0], tooLarge.Bytes);
        var bounded = await feed.ReadAsync(start, new(32, utf8[0] + utf8[1] - 1), Token);
        Assert.Equal([1L], bounded.Events.Select(x => x.Version));
        Assert.True(bounded.HasMore);
        var complete = await feed.ReadAsync(start, new(32, utf8[0] + utf8[1]), Token);
        Assert.Equal([1L, 2L], complete.Events.Select(x => x.Version));
        Assert.False(complete.HasMore);
        Assert.Equal(
            new string('é', 100),
            complete.Events[1].Envelope.GetProperty("payload").GetProperty("note").GetString()
        );
    }

    [Fact]
    public async Task TwoIndependentReducersCommitRowsAndProgressAndResumeWithoutDuplicates()
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await LedgerAsync(connection, 2, 5, Token);
        await SqlAsync(
            connection,
            "INSERT INTO app.reviews VALUES('Tenant', '00000000-0000-0000-0000-000000000091', 'same', 1, 'review.contributed', 1, '{}')",
            Token
        );
        await using var services = Services(connection);
        var feed = Feed(services);
        Assert.Equal(
            ProjectionStatus.Applied,
            (await feed.ProjectNextAsync(Ledger(), Limits, Token)).Status
        );
        Assert.Equal(
            ProjectionStatus.Applied,
            (await feed.ProjectNextAsync(Reviews(), Limits, Token)).Status
        );
        Assert.Equal(
            ProjectionStatus.NoWork,
            (await feed.ProjectNextAsync(Ledger(), Limits, Token)).Status
        );
        Assert.Equal(
            ProjectionStatus.NoWork,
            (await feed.ProjectNextAsync(Reviews(), Limits, Token)).Status
        );
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<Views>();
        Assert.Equal(15, (await database.Set<LedgerView>().SingleAsync(Token)).Amount);
        Assert.Equal(1, (await database.Set<ReviewView>().SingleAsync(Token)).Amount);
        Assert.Equal(
            ProjectionStatus.Failed,
            (await feed.ProjectNextAsync(Ledger(definition: "changed"), Limits, Token)).Status
        );
    }

    [Theory]
    [InlineData("poison")]
    [InlineData("save")]
    [InlineData("constraint")]
    public async Task CallbackFailuresRollBackTheTurnAndPermitFreshRecovery(string failure)
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await using var services = Services(connection);
        var feed = Feed(services);
        var bad = ProjectionFixture.Create<Views>(
            "ledger",
            "v1",
            "ledger-v1",
            async (database, generation, _, token) =>
            {
                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = StreamId,
                        Amount = 999,
                    }
                );
                if (failure == "poison")
                    throw new InvalidOperationException("unknown payload");

                if (failure == "save")
                {
                    // A callback may save in the turn's transaction; a later failure rolls it back.
                    await database.SaveChangesAsync(token);
                    throw new InvalidOperationException("after the callback's save");
                }

                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = Guid.Empty,
                        Amount = -1,
                    }
                );
            }
        );
        if (failure == "constraint")
            await SqlAsync(connection, "ALTER TABLE app.ledger_view ADD CHECK(amount >= 0)", Token);

        var result = await feed.ProjectNextAsync(bad, Limits, Token);
        Assert.Equal(ProjectionStatus.Failed, result.Status);
        await using (var session = new NpgsqlConnection(connection))
        {
            await session.OpenAsync(Token);
            await using var query = new NpgsqlCommand(
                "SELECT count(*) FROM app.ledger_view",
                session
            );
            Assert.Equal(0L, await query.ExecuteScalarAsync(Token));
            await using var checkpoint = new NpgsqlCommand(
                "SELECT count(*) FROM feed.projection_checkpoints",
                session
            );
            Assert.Equal(0L, await checkpoint.ExecuteScalarAsync(Token));
        }

        Assert.Equal(
            ProjectionStatus.Applied,
            (await feed.ProjectNextAsync(Ledger(), Limits, Token)).Status
        );
    }

    // Ending the transaction is an unsupported callback escape, detected but never undone: a
    // commit persists what the turn wrote before it. Committing through EF clears the context's
    // current transaction. Ending the native transaction leaves EF's wrapper current: Npgsql
    // keeps a committed or rolled-back transaction's connection and refuses a disposed one's;
    // closing the connection already failed the connection identity check.
    [Theory]
    [InlineData("ef-commit")]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("dispose")]
    [InlineData("close")]
    public async Task CallbackThatEndsTheNativeTransactionFailsTheTurnWithTheGuardMessage(
        string ending
    )
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await using var services = Services(connection);
        var feed = Feed(services);
        var bad = ProjectionFixture.Create<Views>(
            "ledger",
            "v1",
            "ledger-v1",
            async (database, generation, _, token) =>
            {
                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = StreamId,
                        Amount = 999,
                    }
                );
                var native = database.Database.CurrentTransaction!.GetDbTransaction();
                if (ending == "ef-commit")
                    await database.Database.CurrentTransaction!.CommitAsync(token);
                else if (ending == "commit")
                    await native.CommitAsync(token);
                else if (ending == "rollback")
                    await native.RollbackAsync(token);
                else if (ending == "dispose")
                    await native.DisposeAsync();
                else
                    await database.Database.GetDbConnection().CloseAsync();
            }
        );

        var result = await feed.ProjectNextAsync(bad, Limits, Token);

        Assert.Equal(ProjectionStatus.Failed, result.Status);
        Assert.Equal(
            "The callback replaced or completed the owning transaction.",
            Assert.IsType<InvalidOperationException>(result.Error).Message
        );
        await using (var session = new NpgsqlConnection(connection))
        {
            await session.OpenAsync(Token);
            await using var query = new NpgsqlCommand(
                "SELECT count(*) FROM app.ledger_view",
                session
            );
            Assert.Equal(0L, await query.ExecuteScalarAsync(Token));
            // A commit persists the starting checkpoint row the turn inserted before the callback.
            await using var checkpoint = new NpgsqlCommand(
                "SELECT count(*) FROM feed.projection_checkpoints",
                session
            );
            Assert.Equal(
                ending.EndsWith("commit", StringComparison.Ordinal) ? 1L : 0L,
                await checkpoint.ExecuteScalarAsync(Token)
            );
        }

        Assert.Equal(
            ProjectionStatus.Applied,
            (await feed.ProjectNextAsync(Ledger(), Limits, Token)).Status
        );
    }

    [Fact]
    public async Task ConcurrentWorkerIsBusyAndCancellationRollsBackItsOwnTurn()
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await using var services = Services(connection);
        var feed = Feed(services);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var holding = ProjectionFixture.Create<Views>(
            "ledger",
            "v1",
            "ledger-v1",
            async (database, generation, _, token) =>
            {
                database.Add(
                    new LedgerView
                    {
                        Generation = generation,
                        Id = StreamId,
                        Amount = 999,
                    }
                );
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        );
        var first = feed.ProjectNextAsync(holding, Limits, cancellation.Token);
        await entered.Task.WaitAsync(Token);
        Assert.Equal(
            ProjectionStatus.Busy,
            (await feed.ProjectNextAsync(Ledger(), Limits, Token)).Status
        );
        await cancellation.CancelAsync();
        Assert.Equal(ProjectionStatus.Cancelled, (await first).Status);
        Assert.Equal(
            ProjectionStatus.Applied,
            (await feed.ProjectNextAsync(Ledger(), Limits, Token)).Status
        );
    }

    [Fact]
    public async Task NewGenerationCatchesLiveAppendsAndCutoverUsesExpectedPointerAndCaughtUpFence()
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await using var services = Services(connection);
        var feed = Feed(services);
        await feed.ProjectNextAsync(Ledger(), Limits, Token);
        Assert.Equal(
            ProjectionStatus.Activated,
            (await feed.ActivateAsync("ledger", "v1", null, Token)).Status
        );
        await LedgerAsync(connection, 2, 5, Token);
        Assert.Equal(
            ProjectionStatus.AlreadyActive,
            (await feed.ActivateAsync("ledger", "v1", null, Token)).Status
        );
        await feed.ProjectNextAsync(Ledger("v2"), new(1, 1024 * 1024), Token);
        Assert.Equal(
            ProjectionStatus.NotCaughtUp,
            (await feed.ActivateAsync("ledger", "v2", "v1", Token)).Status
        );
        await feed.ProjectNextAsync(Ledger("v2"), Limits, Token);
        await LedgerAsync(connection, 3, 7, Token);
        Assert.Equal(
            ProjectionStatus.NotCaughtUp,
            (await feed.ActivateAsync("ledger", "v2", "v1", Token)).Status
        );
        await feed.ProjectNextAsync(Ledger("v2"), Limits, Token);
        Assert.Equal(
            ProjectionStatus.Conflict,
            (await feed.ActivateAsync("ledger", "v2", null, Token)).Status
        );
        Assert.Equal(
            ProjectionStatus.Activated,
            (await feed.ActivateAsync("ledger", "v2", "v1", Token)).Status
        );
        Assert.Equal(
            ProjectionStatus.AlreadyActive,
            (await feed.ActivateAsync("ledger", "v2", "v1", Token)).Status
        );
        // The retired generation still projects; the pointer, not the amount, names the winner.
        await feed.ProjectNextAsync(Ledger(), Limits, Token);
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        await using var query = new NpgsqlCommand(
            "SELECT a.generation, v.amount FROM app.ledger_view v JOIN feed.projection_active a ON a.name = 'ledger' AND a.generation = v.generation",
            session
        );
        await using var reader = await query.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        Assert.Equal(("v2", 22), (reader.GetString(0), reader.GetInt32(1)));
        Assert.False(await reader.ReadAsync(Token));
    }

    [Theory]
    [InlineData("UPDATE app.ledger SET schema = 2")]
    [InlineData("DELETE FROM app.ledger")]
    [InlineData("TRUNCATE app.ledger")]
    public async Task RetainedSourceMutationIsRefused(string sql)
    {
        string connection = await SetupAsync();
        await LedgerAsync(connection, 1, 10, Token);
        await Assert.ThrowsAsync<PostgresException>(() => SqlAsync(connection, sql, Token));
    }

    // Feed commands set no timeout of their own: they inherit the connection string's Command
    // Timeout (30 s by default), not EF's, here 1 s (ADR 0050's ADO.NET convention).
    [Fact]
    public async Task CommandsInheritTheConnectionStringTimeoutRatherThanEfs()
    {
        string connection = await SetupAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<Views>(options =>
                options.UseNpgsql(connection, npgsql => npgsql.CommandTimeout(1))
            )
            .BuildServiceProvider();
        await using var holder = new NpgsqlConnection(connection);
        await holder.OpenAsync(Token);
        await using var transaction = await holder.BeginTransactionAsync(Token);
        await using (
            var exclusive = new NpgsqlCommand(
                $"LOCK TABLE {Location.Schema}.feed_head",
                holder,
                transaction
            )
        )
            await exclusive.ExecuteNonQueryAsync(Token);

        var read = Feed(services).ReadAsync(FeedCursor.Start(Location.FeedId), Limits, Token);
        await WaitLockedAsync(connection, Token);
        await Task.Delay(TimeSpan.FromSeconds(2), Token);
        await transaction.CommitAsync(Token);

        Assert.False((await read).HasMore);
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

    private async Task<string> SetupAsync(bool install = true)
    {
        string connection = await postgres.CreateDatabaseAsync(Token);
        await SchemaAsync(connection, Token);
        if (install)
            await InstallAsync(connection, Token);

        return connection;
    }

    private async Task<string> SetupAsync(string encoding)
    {
        // Only the test's own encoding constants and generated database name are interpolated.
        var builder = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync(Token));
        string database = $"{builder.Database}_{encoding.ToLowerInvariant()}";
        await SqlAsync(
            builder.ConnectionString,
            $"CREATE DATABASE \"{database}\" ENCODING '{encoding}' LOCALE 'C' TEMPLATE template0",
            Token
        );
        builder.Database = database;
        string connection = builder.ConnectionString;
        await SchemaAsync(connection, Token);
        await InstallAsync(connection, Token);
        return connection;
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
