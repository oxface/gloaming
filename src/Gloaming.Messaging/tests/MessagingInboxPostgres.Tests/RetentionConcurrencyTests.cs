using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.Tests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.Tests;

// A retention batch beside intake, another batch, a processing step and a redrive.
public sealed class RetentionConcurrencyTests(PostgreSqlFixture postgres)
{
    [Fact(Timeout = 60_000)]
    public async Task Intake_ReceiptDeletedBeforeComparison_QueuesTheDeliveryAgain()
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await DatabaseAsync(postgres);
        var message = Message();
        await using (var initial = Provider(connection))
        {
            await ReceiveAsync(initial, message);
            Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(initial));
        }

        await using var gate = new NpgsqlConnection(connection);
        await gate.OpenAsync(token);
        await using (
            var install = new NpgsqlCommand(
                """
                SELECT pg_advisory_lock(282001);
                CREATE FUNCTION receiver.pause_intake() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF current_setting('application_name') = 'intake-delete-gap' THEN
                        PERFORM pg_advisory_xact_lock(282001);
                    END IF;
                    RETURN NULL;
                END; $$;
                CREATE TRIGGER pause_intake AFTER INSERT ON receiver.inbox
                    FOR EACH STATEMENT EXECUTE FUNCTION receiver.pause_intake();
                """,
                gate
            )
        )
            await install.ExecuteNonQueryAsync(Token);

        string named = new NpgsqlConnectionStringBuilder(connection)
        {
            ApplicationName = "intake-delete-gap",
        }.ConnectionString;
        await using var contender = Provider(named);
        var arrival = ReceiveAsync(contender, message);
        try
        {
            await PostgreSqlSessions.WaitForBlockedAsync(
                connection,
                applicationName: "intake-delete-gap",
                waitEvent: "advisory",
                cancellationToken: Token
            );
            await SqlAsync(connection, "DELETE FROM receiver.inbox WHERE processed_at IS NOT NULL");
        }
        finally
        {
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(282001)", gate);
            await release.ExecuteNonQueryAsync(Token);
        }

        Assert.Equal(
            InboxReceiveResult.Queued,
            await arrival.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        await using var fresh = Context(connection);
        Assert.Null((await fresh.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
        Assert.Single(await fresh.Set<HandledItem>().ToArrayAsync(Token));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Intake_BesideAnOpenDeletion_WaitsAndFollowsItsCommitOrRollback(
        bool deleteCommits,
        bool changed
    )
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await DatabaseAsync(postgres);
        var message = Message();
        await using (var initial = Provider(connection))
            await ReceiveAsync(initial, message);

        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        await using var deleting = new NpgsqlConnection(connection);
        await deleting.OpenAsync(token);
        await using var transaction = await deleting.BeginTransactionAsync(token);
        await using (
            var command = new NpgsqlCommand(
                "DELETE FROM receiver.inbox WHERE processed_at IS NOT NULL",
                deleting,
                transaction
            )
        )
            Assert.Equal(1, await command.ExecuteNonQueryAsync(token));

        await using var provider = Provider(Named(connection, "intake-delete-wait"));
        var arrival = ReceiveAsync(
            provider,
            changed ? Message(message.MessageId, "{\"value\":2}") : message
        );
        await PostgreSqlSessions.WaitForBlockedAsync(
            connection,
            applicationName: "intake-delete-wait",
            cancellationToken: Token
        );
        if (deleteCommits)
            await transaction.CommitAsync(token);
        else
            await transaction.RollbackAsync(token);

        if (!deleteCommits && changed)
            await Assert.ThrowsAsync<InboxMessageConflictException>(() => arrival);
        else
            Assert.Equal(
                deleteCommits ? InboxReceiveResult.Queued : InboxReceiveResult.AlreadyReceived,
                await arrival
            );

        await using var read = Context(connection);
        var retained = await read.Set<InboxRow>().SingleAsync(token);
        Assert.Equal(deleteCommits, retained.ProcessedAt is null);
    }

    // Two open batches with different sizes and cutoffs, of which each has room for receipts that the
    // other holds. The IDs are in the reverse order of the times, by which a batch takes the oldest.
    [Fact]
    public async Task InboxRetention_BesideAnotherCleanerOfTheLane_DeletesTheOldestThatAreFree()
    {
        string connection = await DatabaseAsync(postgres);
        await ReceiveProcessedAsync(connection, 5);

        await using var first = await CleanerAsync(connection);
        await using var second = await CleanerAsync(connection);
        Assert.Equal(2, await DeleteOnAsync(first, Cutoff, 2));
        // The second batch has room for receipt 1, which is exactly at its cutoff.
        var earlier = new DateTimeOffset(2019, 12, 31, 23, 59, 0, TimeSpan.Zero);
        Assert.Equal(2, await DeleteOnAsync(second, earlier, 3));
        Assert.Equal(1, await DeleteOnAsync(first, Cutoff, 10));
        await first.Transaction.RollbackAsync(Token);
        await second.Transaction.CommitAsync(Token);

        Assert.Equal([Id(1), Id(4), Id(5)], await StoredIdsAsync(connection));
    }

    // A deletion waits for every lock on a row, also for the weakest, which a foreign key to the
    // table takes. So the read asks for the strongest, and passes a receipt that it can't have.
    [Fact]
    public async Task InboxRetention_BesideAReaderThatHoldsAReceipt_PassesItWithoutWaiting()
    {
        string connection = await DatabaseAsync(postgres);
        await ReceiveProcessedAsync(connection, 3);

        await using var reader = await CleanerAsync(connection);
        await using (
            var hold = new NpgsqlCommand(
                $"SELECT FROM receiver.inbox WHERE message_id = '{Id(3)}' FOR KEY SHARE",
                reader.Connection,
                reader.Transaction
            )
        )
            await hold.ExecuteNonQueryAsync(Token);

        await using var retention = await CleanerAsync(connection);
        Assert.Equal(2, await DeleteOnAsync(retention, Cutoff, 2));
        await retention.Transaction.CommitAsync(Token);

        Assert.Equal([Id(3)], await StoredIdsAsync(connection));
    }

    // The batch has room for the delivery that waits, and must leave it to a processor.
    [Fact]
    public async Task Processing_BesideAnOpenRetentionBatch_StillGetsTheWaitingDelivery()
    {
        string connection = await DatabaseAsync(postgres);
        await ReceiveProcessedAsync(connection, 2);
        await using var provider = Provider(connection);
        var waiting = Message();
        await ReceiveAsync(provider, waiting);

        await using var retention = await CleanerAsync(connection);
        Assert.Equal(2, await DeleteOnAsync(retention, Cutoff, 10));
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await retention.Transaction.CommitAsync(Token);

        Assert.Equal([waiting.MessageId], await StoredIdsAsync(connection));
        await using var fresh = Context(connection);
        Assert.Single(await fresh.Set<HandledItem>().ToArrayAsync(Token));
    }

    [Theory(Timeout = 60_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InboxRetention_BesideAnOpenProcessingStep_DeletesItsDeliveryOnlyAfterACommittedCompletion(
        bool rejectCompletion
    )
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await DatabaseAsync(postgres);
        await using var intake = Provider(connection);
        await ReceiveAsync(intake, Message());
        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        var active = Message();
        await ReceiveAsync(intake, active);
        await using var gate = await HoldSqlAsync(
            connection,
            """
            SELECT pg_advisory_lock(282003);
            CREATE FUNCTION receiver.hold_completion() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(282003);
                IF current_setting('application_name') = 'processing-rollback' THEN
                    RAISE EXCEPTION 'reject completion';
                END IF;
                RETURN NEW;
            END; $$;
            CREATE TRIGGER hold_completion BEFORE UPDATE ON receiver.inbox FOR EACH ROW
                WHEN (NEW.processed_at IS NOT NULL) EXECUTE FUNCTION receiver.hold_completion();
            """
        );
        string name = rejectCompletion ? "processing-rollback" : "processing-commit";
        await using var processor = Provider(Named(connection, name));
        var processing = ProcessAsync(processor);
        await PostgreSqlSessions.WaitForBlockedAsync(
            connection,
            applicationName: name,
            waitEvent: "advisory",
            cancellationToken: Token
        );
        await using var maintenance = Context(connection);
        Assert.Equal(
            1,
            await maintenance.DeleteProcessedAsync("render", "exports", Cutoff, 10, token)
        );
        Assert.Equal(
            0,
            await maintenance.DeleteProcessedAsync("render", "exports", Cutoff, 10, token)
        );
        Assert.Null(
            (await maintenance.Set<InboxRow>().AsNoTracking().SingleAsync(token)).ProcessedAt
        );
        await ReleaseSqlAsync(gate, 282003);
        if (rejectCompletion)
            Assert.Equal(InboxProcessingResult.FailureRecorded, await processing);
        else
            Assert.Equal(InboxProcessingResult.Processed, await processing);

        DateTimeOffset after = await DatabaseNowAsync(maintenance);
        Assert.Equal(
            rejectCompletion ? 0 : 1,
            await maintenance.DeleteProcessedAsync("render", "exports", after, 10, token)
        );
        Assert.Equal(
            rejectCompletion ? 0 : 1,
            await maintenance.Set<HandledItem>().CountAsync(token)
        );
        if (rejectCompletion)
        {
            var retained = await maintenance.Set<InboxRow>().AsNoTracking().SingleAsync(token);
            Assert.Equal(active.MessageId, retained.MessageId);
            Assert.Null(retained.ProcessedAt);
            Assert.Equal(1, retained.FailureCount);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task DeadLetter_DuringAndAfterItsRedrive_IsKeptByRetention()
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await DatabaseAsync(postgres);
        await using var intake = Provider(connection);
        var message = Message();
        await ReceiveAsync(intake, message);
        await SqlAsync(
            connection,
            """
            UPDATE receiver.inbox SET received_at = '2019-01-01Z', failure_count = 1, failures_since_redrive = 1,
                revision = 1, last_failed_at = '2020-01-01Z', last_failure_code = 'review', dead_lettered_at = '2020-01-01Z';
            """
        );
        var services = Services(Named(connection, "operator-retention"));
        services.AddPostgresInboxDeadLetters<InboxConsumer>(Inbox);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();
        var observed = (await letters.GetAsync("render", "exports", message.MessageId, token))!;
        await using var gate = await HoldSqlAsync(
            connection,
            """
            SELECT pg_advisory_lock(282004);
            CREATE FUNCTION receiver.hold_operator() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_advisory_xact_lock(282004); RETURN NEW; END; $$;
            CREATE TRIGGER hold_operator BEFORE UPDATE ON receiver.inbox FOR EACH ROW
                WHEN (OLD.dead_lettered_at IS NOT NULL AND NEW.dead_lettered_at IS NULL)
                EXECUTE FUNCTION receiver.hold_operator();
            """
        );
        var redrive = letters.RedriveAsync(
            "render",
            "exports",
            message.MessageId,
            observed.ReceiptId,
            observed.Revision,
            token
        );
        await PostgreSqlSessions.WaitForBlockedAsync(
            connection,
            applicationName: "operator-retention",
            waitEvent: "advisory",
            cancellationToken: Token
        );
        await using var maintenance = Context(connection);
        Assert.Equal(
            0,
            await maintenance.DeleteProcessedAsync("render", "exports", Cutoff, 10, token)
        );
        await ReleaseSqlAsync(gate, 282004);
        Assert.Equal(DeadLetterRedriveResult.Redriven, await redrive);
        Assert.Equal(
            0,
            await maintenance.DeleteProcessedAsync("render", "exports", Cutoff, 10, token)
        );
        var row = await maintenance.Set<InboxRow>().AsNoTracking().SingleAsync(token);
        Assert.Equal(observed.ReceiptId, row.ReceiptId);
        Assert.Null(row.ProcessedAt);
        Assert.Null(row.DeadLetteredAt);
        Assert.Equal(1, row.RedriveCount);
    }

    // Receipts numbered from 1, each processed a minute before the one with the number below it.
    private static async Task ReceiveProcessedAsync(string connection, int count)
    {
        await using var provider = Provider(connection);
        for (int number = 1; number <= count; number++)
        {
            await ReceiveAsync(provider, Message(Id(number)));
            await SqlAsync(
                connection,
                $"UPDATE receiver.inbox SET processed_at = timestamptz '2020-01-01Z' - interval '{number} minutes' WHERE message_id = '{Id(number)}'"
            );
        }
    }

    // A session with an open transaction. A wait for a lock fails by itself (55P03), so that a slow
    // run is not taken for a blocked one.
    private static async Task<Cleaner> CleanerAsync(string connection)
    {
        var session = new NpgsqlConnection(connection);
        await session.OpenAsync(Token);
        var transaction = await session.BeginTransactionAsync(Token);
        await using var limit = new NpgsqlCommand(
            "SET LOCAL lock_timeout = '5s'",
            session,
            transaction
        );
        await limit.ExecuteNonQueryAsync(Token);
        return new(session, transaction);
    }

    private static Task<int> DeleteOnAsync(
        Cleaner cleaner,
        DateTimeOffset processedBefore,
        int batchSize
    ) =>
        PostgresInboxRetention.DeleteProcessedBatchAsync(
            cleaner.Transaction,
            Inbox,
            "render",
            "exports",
            processedBefore,
            batchSize,
            Token
        );

    private static async Task<Guid[]> StoredIdsAsync(string connection)
    {
        await using var database = Context(connection);
        return await database
            .Set<InboxRow>()
            .OrderBy(row => row.MessageId)
            .Select(row => row.MessageId)
            .ToArrayAsync(Token);
    }

    // PostgreSQL orders these IDs as their numbers.
    private static Guid Id(int number) => new(number, 0, 0, new byte[8]);

    private static string Named(string connection, string name) =>
        new NpgsqlConnectionStringBuilder(connection) { ApplicationName = name }.ConnectionString;

    private static async Task<NpgsqlConnection> HoldSqlAsync(string connection, string sql)
    {
        var native = new NpgsqlConnection(connection);
        try
        {
            await native.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, native);
            await command.ExecuteNonQueryAsync(Token);
            return native;
        }
        catch
        {
            await native.DisposeAsync();
            throw;
        }
    }

    private static async Task ReleaseSqlAsync(NpgsqlConnection connection, int key)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<DateTimeOffset> DatabaseNowAsync(DbContext database) =>
        new(
            await database
                .Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"")
                .SingleAsync(Token)
        );

    private sealed record Cleaner(NpgsqlConnection Connection, NpgsqlTransaction Transaction)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }
}
