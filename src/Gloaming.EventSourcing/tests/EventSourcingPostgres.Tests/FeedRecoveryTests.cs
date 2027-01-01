using System.Data.Common;
using System.Transactions;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.FeedBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.EventSourcing.FeedProof.FeedConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// PostgreSQL recovery: death of a native writer's or a turn's session, writer cancellation,
// installation beside native writers, activation fencing an actual writer, overlapping operators
// and reader snapshots across cutover.
public sealed class FeedRecoveryTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly FeedLimits Limits = new(32, 1024 * 1024);
    private readonly PostgresFeedHarness _harness = new(postgres);

    // The unchanged statement of a native writer that has no Gloaming reference or feed awareness.
    private const string NativeLedgerInsert = """
        INSERT INTO app.ledger VALUES(@id, '00000000-0000-0000-0000-000000000082', @version,
            'ledger.adjusted', 1, now(), '{"amount":10}')
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminatedWriterSession_BeforeOrAfterCommit_PublishesOnlyCommittedRows(
        bool committed
    )
    {
        string connection = await _harness.CreateAsync();
        var (session, transaction) = await NativeInsertAsync(connection, 1);
        if (committed)
            await transaction.CommitAsync(Token);

        var before = await _harness.ReadAsync(connection, _harness.Start, Limits);
        Assert.Equal(committed ? 1 : 0, before.Events.Count);
        // Terminate the writer's backend as process death would, without a client rollback.
        await TerminateAsync(connection, session.ProcessID);
        await session.DisposeAsync();
        await _harness.LedgerAsync(connection, committed ? 2 : 1, 5);
        var after = await _harness.ReadAsync(connection, before.Next, Limits);
        Assert.Equal(committed ? 2 : 1, Assert.Single(after.Events).Version);
        Assert.Equal(committed ? 3 : 2, after.ObservedHead);
    }

    // The turn's session ends before the output is saved or after it, as when the projecting
    // process dies: no client rolls back, and the server drops what the session had not committed.
    [Theory]
    [InlineData("staged")]
    [InlineData("saved")]
    public async Task Turn_WhenItsSessionDiesBeforeCommit_LeavesNoOutputAndItsEventsForTheNextTurn(
        string phase
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        var death = new SessionDeath(phase, pid => TerminateAsync(connection, pid));
        Exception? failure;
        await using (var dying = _harness.Services(connection, death))
            failure = await Record.ExceptionAsync(() =>
                _harness.Runner(dying).ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token)
            );

        Assert.Equal(0, await _harness.CountAsync(connection, _harness.Table("ledger_view")));
        await using var services = _harness.Services(connection);
        var result = await _harness
            .Runner(services)
            .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        Assert.Equal(ProjectionTurnStatus.Applied, result.Status);
        await using var scope = services.CreateAsyncScope();
        var views = scope.ServiceProvider.GetRequiredService<Views>();
        Assert.Equal(10, (await views.Set<LedgerView>().SingleAsync(Token)).Amount);
        Assert.Equal(
            PostgresErrorCodes.AdminShutdown,
            Assert.IsType<PostgresException>(failure).SqlState
        );
    }

    // The same death under a strategy that retries: what the driver really reports of a lost session
    // repeats the turn in another one.
    [Theory]
    [InlineData("staged")]
    [InlineData("saved")]
    public async Task Turn_WhenItsSessionDiesBeforeCommitOnARetryingContext_IsRepeatedAndAppliesOnce(
        string phase
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        var death = new SessionDeath(phase, pid => TerminateAsync(connection, pid));
        await using var services = Retrying(connection, death);

        var result = await _harness
            .Runner(services)
            .ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);

        Assert.Equal(ProjectionTurnStatus.Applied, result.Status);
        Assert.Equal(2, death.Contexts.Distinct().Count());
        Assert.Equal(10, await AmountAsync(services));
    }

    // The session dies as the commit is sent, so the database never applied it, and the caller learns
    // only that the outcome is unknown.
    [Fact]
    public async Task Turn_WhenItsSessionDiesAtTheCommitOnARetryingContext_IsUnconfirmedAndNotRepeated()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        var death = new SessionDeath("committing", pid => TerminateAsync(connection, pid));
        await using var services = Retrying(connection, death);
        var runner = _harness.Runner(services);

        var uncertain = await Assert.ThrowsAsync<CommitNotConfirmedException>(() =>
            runner.ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token)
        );

        Assert.IsType<PostgresException>(uncertain.InnerException);
        Assert.Single(death.Contexts);
        Assert.Equal(0, await _harness.CountAsync(connection, _harness.Table("ledger_view")));
        Assert.Equal(
            ProjectionTurnStatus.Applied,
            (await runner.ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token)).Status
        );
        Assert.Equal(10, await AmountAsync(services));
    }

    // A failure that EF's strategy repeats, and a caller who catches the driver's exception.
    [Fact]
    public async Task Activation_WhoseTransientFailurePersistsOnARetryingContext_ThrowsItAsItOccurred()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var services = _harness.RetryingServices(connection, maxRetryCount: 1, _ =>
        { });
        await ProjectOnceAsync(connection);
        await _harness.SqlAsync(
            connection,
            $"""
            CREATE SEQUENCE app.refusals;
            CREATE FUNCTION app.refuse() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM nextval('app.refusals');
            RAISE EXCEPTION 'injected' USING ERRCODE = '{PostgresErrorCodes.SerializationFailure}'; END; $$;
            CREATE TRIGGER refuse BEFORE INSERT ON {_harness.FeedTable("projection_active")}
            FOR EACH ROW EXECUTE FUNCTION app.refuse();
            """
        );

        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            _harness.Runner(services).ActivateAsync("ledger", "v1", null, Token)
        );

        Assert.Equal(PostgresErrorCodes.SerializationFailure, failure.SqlState);
        // A sequence keeps its value over a rollback, so it counts the attempts.
        Assert.Equal(
            2L,
            await _harness.ScalarAsync(connection, "SELECT last_value FROM app.refusals")
        );
    }

    private async Task ProjectOnceAsync(string connection)
    {
        await using var services = _harness.Services(connection);
        await _harness.Runner(services).ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
    }

    private ServiceProvider Retrying(string connection, SessionDeath death) =>
        _harness.RetryingServices(connection, maxRetryCount: 1, options =>
            options.AddInterceptors(death)
        );

    private static async Task<int> AmountAsync(ServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var views = scope.ServiceProvider.GetRequiredService<Views>();
        return (await views.Set<LedgerView>().SingleAsync(Token)).Amount;
    }

    [Fact]
    public async Task Installation_BesideAnOpenNativeWriter_WaitsForItAndCapturesLaterWrites()
    {
        string connection = await _harness.CreateAsync(install: false);
        var (old, oldTransaction) = await NativeInsertAsync(connection, 1);
        await using (old)
        {
            await using var migration = new NpgsqlConnection(connection);
            await migration.OpenAsync(Token);
            await using var transaction = await migration.BeginTransactionAsync(Token);
            await using var installer = new NpgsqlCommand(
                _harness.InstallSql(_harness.Sources),
                migration,
                transaction
            );
            var installing = installer.ExecuteNonQueryAsync(Token);
            await FeedTests.WaitBlockedAsync(connection, migration.ProcessID, Token);
            await oldTransaction.CommitAsync(Token);
            await installing;
            await transaction.CommitAsync(Token);
        }

        // The same native statement is captured after installation.
        var (after, afterTransaction) = await NativeInsertAsync(connection, 2);
        await using (after)
            await afterTransaction.CommitAsync(Token);

        var page = await _harness.ReadAsync(connection, _harness.Start, Limits);
        Assert.Equal([1L, 2L], page.Events.Select(x => x.Position));
        Assert.Equal([1L, 2L], page.Events.Select(x => x.Version));
    }

    [Fact]
    public async Task FeedPosition_AfterABlockedWriterIsCancelled_IsNotConsumed()
    {
        string connection = await _harness.CreateAsync();
        await using var holder = await _harness.OpenAsync(connection);
        await using var transaction = await holder.BeginTransactionAsync(Token);
        await _harness.LedgerAsync(transaction, 1, 10);
        await using var writer = new NpgsqlConnection(connection);
        await writer.OpenAsync(Token);
        await using var writerTransaction = await writer.BeginTransactionAsync(Token);
        await using var insert = new NpgsqlCommand(NativeLedgerInsert, writer, writerTransaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("version", 2L);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var blocked = insert.ExecuteNonQueryAsync(cancellation.Token);
        await FeedTests.WaitBlockedAsync(connection, writer.ProcessID, Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        await transaction.CommitAsync(Token);
        await _harness.LedgerAsync(connection, 2, 5);
        var page = await _harness.ReadAsync(connection, _harness.Start, Limits);
        Assert.Equal([2L, 3L], page.Events.Select(x => x.Position));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Activation_WhileAWriterIsOpen_WaitsThenIsCancelledOrFoundNotCaughtUp(
        bool cancel
    )
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        var settings = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "feed_activation_proof",
        };
        await using var services = _harness.Services(settings.ConnectionString);
        var runner = _harness.Runner(services);
        await runner.ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        await runner.ProjectNextAsync(Ledger("v2"), LedgerProjection, Limits, Token);
        Assert.Equal(
            ActivationStatus.Activated,
            (await runner.ActivateAsync("ledger", "v1", null, Token)).Status
        );
        await using var writer = await _harness.OpenAsync(connection);
        await using var transaction = await writer.BeginTransactionAsync(Token);
        await _harness.LedgerAsync(transaction, 2, 5);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var activating = runner.ActivateAsync("ledger", "v2", "v1", cancellation.Token);
        await WaitNamedLockAsync(connection, Token);
        if (cancel)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CancelledWait.CancelAsync(activating, cancellation)
            );
        }

        await transaction.CommitAsync(Token);
        if (!cancel)
            Assert.Equal(ActivationStatus.NotCaughtUp, (await activating).Status);

        Assert.Equal(
            "v1",
            await _harness.ScalarAsync(
                connection,
                "SELECT generation FROM feed.projection_active WHERE name = 'ledger'"
            )
        );
        await runner.ProjectNextAsync(Ledger("v2"), LedgerProjection, Limits, Token);
        Assert.Equal(
            ActivationStatus.Activated,
            (await runner.ActivateAsync("ledger", "v2", "v1", Token)).Status
        );
    }

    // Both operators expect v1. A held lock on the feed entries stops whichever activation reaches
    // its catch-up check first, so the second runs into the first instead of after its commit:
    // two sessions wait before either has written. One activates and the other then sees the
    // changed pointer.
    [Fact]
    public async Task TwoActivations_ExpectingTheSamePointer_EndAsOneActivatedAndOneConflict()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var services = _harness.Services(connection);
        var runner = _harness.Runner(services);
        foreach (string generation in new[] { "v1", "v2", "v3" })
            await runner.ProjectNextAsync(Ledger(generation), LedgerProjection, Limits, Token);

        await runner.ActivateAsync("ledger", "v1", null, Token);
        await using var holder = new NpgsqlConnection(connection);
        await holder.OpenAsync(Token);
        Task<ActivationResult[]> results;
        await using (var hold = await holder.BeginTransactionAsync(Token))
        {
            await using (
                var lockEntries = new NpgsqlCommand(
                    "LOCK TABLE feed.feed_entries IN ACCESS EXCLUSIVE MODE",
                    holder,
                    hold
                )
            )
                await lockEntries.ExecuteNonQueryAsync(Token);

            results = Task.WhenAll(
                runner.ActivateAsync("ledger", "v2", "v1", Token),
                runner.ActivateAsync("ledger", "v3", "v1", Token)
            );
            await using var observer = new NpgsqlConnection(connection);
            await observer.OpenAsync(Token);
            await using var blocked = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
                observer
            );
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            while ((long)(await blocked.ExecuteScalarAsync(deadline.Token))! < 2)
                await Task.Delay(20, deadline.Token);

            await hold.RollbackAsync(Token);
        }

        var outcomes = await results;
        var winner = Assert.Single(outcomes, x => x.Status == ActivationStatus.Activated);
        Assert.Single(outcomes, x => x.Status == ActivationStatus.Conflict);
        string expected = ReferenceEquals(winner, outcomes[0]) ? "v2" : "v3";
        Assert.Equal(
            expected,
            await _harness.ScalarAsync(
                connection,
                "SELECT generation FROM feed.projection_active WHERE name = 'ledger'"
            )
        );
    }

    [Fact]
    public async Task ReaderStatement_SpanningACutover_SeesTheGenerationItStartedWith()
    {
        string connection = await _harness.CreateAsync();
        await _harness.LedgerAsync(connection, 1, 10);
        await using var services = _harness.Services(connection);
        var runner = _harness.Runner(services);
        await runner.ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token);
        await runner.ProjectNextAsync(Ledger("v2"), LedgerProjection, Limits, Token);
        await runner.ActivateAsync("ledger", "v1", null, Token);
        await using var gate = new NpgsqlConnection(connection);
        await gate.OpenAsync(Token);
        await using var transaction = await gate.BeginTransactionAsync(Token);
        await using (
            var acquire = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(918273646::bigint)",
                gate,
                transaction
            )
        )
            await acquire.ExecuteNonQueryAsync(Token);

        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(Token);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        Task<(string Active, string Output, int Amount)> reading = ReadAsync(blocked: true);
        try
        {
            // PostgreSQL has established this statement's snapshot before reaching the held lock.
            await FeedTests.WaitBlockedAsync(connection, observer.ProcessID, Token);
            Assert.Equal(
                ActivationStatus.Activated,
                (await runner.ActivateAsync("ledger", "v2", "v1", Token)).Status
            );
            await transaction.CommitAsync(Token);
            Assert.Equal(("v1", "v1", 10), await reading);
            Assert.Equal(("v2", "v2", 10), await ReadAsync(blocked: false));
        }
        finally
        {
            await lifetime.CancelAsync();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await reading.WaitAsync(cleanup.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        async Task<(string Active, string Output, int Amount)> ReadAsync(bool blocked)
        {
            await using var query = new NpgsqlCommand(
                (
                    blocked
                        ? "WITH boundary AS MATERIALIZED (SELECT pg_advisory_xact_lock(918273646::bigint)) "
                        : ""
                )
                    + "SELECT a.generation, v.generation, v.amount FROM "
                    + (blocked ? "boundary CROSS JOIN " : "")
                    + "feed.projection_active a JOIN app.ledger_view v ON v.generation = a.generation WHERE a.name = 'ledger'",
                observer
            );
            await using var reader = await query.ExecuteReaderAsync(lifetime.Token);
            Assert.True(await reader.ReadAsync(lifetime.Token));
            var selected = (reader.GetString(0), reader.GetString(1), reader.GetInt32(2));
            Assert.False(await reader.ReadAsync(lifetime.Token));
            return selected;
        }
    }

    // The runner owns a fresh native context: one whose connection is already open, or enlisted in
    // a distributed transaction, is refused before the feed is touched. EF would begin on the open
    // connection, so only the runner refuses that one; on an enlisted connection EF refuses too.
    [Fact]
    public async Task Context_EnlistedInAnotherTransaction_IsRejectedByTheRunner()
    {
        string connection = await _harness.CreateAsync();
        await using var native = new NpgsqlConnection(connection);
        await native.OpenAsync(Token);
        await using var open = Services(null);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _harness.Runner(open).ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token)
        );

        using var enlisted = new CommittableTransaction();
        native.EnlistTransaction(enlisted);
        await using (var insert = new NpgsqlCommand(NativeLedgerInsert, native))
        {
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("version", 1L);
            await insert.ExecuteNonQueryAsync(Token);
        }

        await using var services = Services(enlisted);
        Assert.Null(Transaction.Current);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _harness.Runner(services).ProjectNextAsync(Ledger(), LedgerProjection, Limits, Token)
        );
        enlisted.Rollback();
        Assert.Empty((await _harness.ReadAsync(connection, _harness.Start, Limits)).Events);

        ServiceProvider Services(Transaction? enlistment) =>
            new ServiceCollection()
                .AddScoped(_ =>
                {
                    var context = new Views(
                        new DbContextOptionsBuilder<Views>().UseNpgsql(native).Options
                    );
                    if (enlistment is not null)
                        context.Database.EnlistTransaction(enlistment);

                    return context;
                })
                .BuildServiceProvider();
    }

    private static async Task<(
        NpgsqlConnection Session,
        NpgsqlTransaction Transaction
    )> NativeInsertAsync(string connection, long version)
    {
        var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        var transaction = await session.BeginTransactionAsync(Token);
        await using var insert = new NpgsqlCommand(NativeLedgerInsert, session, transaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("version", version);
        await insert.ExecuteNonQueryAsync(Token);
        return (session, transaction);
    }

    // Ends the session of the first context that saves: before its save, after it, or as its commit
    // begins.
    private sealed class SessionDeath(string phase, Func<int, Task> terminate)
        : SaveChangesInterceptor,
            IDbTransactionInterceptor
    {
        // The contexts that reached a save.
        public List<DbContext> Contexts { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Contexts.Add(eventData.Context!);
            await DieAsync("staged", eventData);
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default
        )
        {
            await DieAsync("saved", eventData);
            return result;
        }

        public async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            await DieAsync("committing", eventData);
            return result;
        }

        private async Task DieAsync(string reached, DbContextEventData eventData)
        {
            if (reached == phase && Contexts.Count == 1)
                await terminate(
                    ((NpgsqlConnection)eventData.Context!.Database.GetDbConnection()).ProcessID
                );
        }
    }

    // Returns once the server process is gone, and with it the session's transaction and locks.
    private static async Task TerminateAsync(string connection, int pid)
    {
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync(Token);
        await using var terminate = new NpgsqlCommand(
            "SELECT pg_terminate_backend(@pid, 10000)",
            admin
        );
        terminate.Parameters.AddWithValue("pid", pid);
        Assert.True((bool)(await terminate.ExecuteScalarAsync(Token))!);
    }

    private static async Task WaitNamedLockAsync(string connection, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(deadline.Token);
        while (true)
        {
            await using var query = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE application_name = 'feed_activation_proof' AND wait_event_type = 'Lock')",
                observer
            );
            if ((bool)(await query.ExecuteScalarAsync(deadline.Token))!)
                return;

            await Task.Delay(20, deadline.Token);
        }
    }
}
