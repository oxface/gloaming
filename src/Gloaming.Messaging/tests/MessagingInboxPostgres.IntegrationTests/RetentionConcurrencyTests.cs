using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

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

    [Fact(Timeout = 60_000)]
    public async Task InboxRetention_CompetingForOneBatch_WaitsWhilePendingDeliveriesAreProcessed()
    {
        var token = TestContext.Current.CancellationToken;
        string connection = await DatabaseAsync(postgres);
        await using var provider = Provider(connection);
        for (int i = 0; i < 3; i++)
            await ReceiveAsync(provider, Message());

        await SqlAsync(connection, "UPDATE receiver.inbox SET processed_at = '2020-01-01Z'");
        var pending = Message();
        await ReceiveAsync(provider, pending);
        await using var gate = await HoldSqlAsync(
            connection,
            """
            SELECT pg_advisory_lock(282002);
            CREATE FUNCTION receiver.hold_delete() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF current_setting('application_name') = 'cleaner-first' THEN
                    PERFORM pg_advisory_xact_lock(282002);
                END IF;
                RETURN OLD;
            END; $$;
            CREATE TRIGGER hold_delete BEFORE DELETE ON receiver.inbox FOR EACH ROW EXECUTE FUNCTION receiver.hold_delete();
            """
        );
        await using var first = Context(Named(connection, "cleaner-first"));
        await using var second = Context(Named(connection, "cleaner-second"));
        var firstCall = first.DeleteProcessedAsync("render", "exports", Cutoff, 1, token);
        await PostgreSqlSessions.WaitForBlockedAsync(
            connection,
            applicationName: "cleaner-first",
            waitEvent: "advisory",
            cancellationToken: Token
        );
        var secondCall = second.DeleteProcessedAsync("render", "exports", Cutoff, 1, token);
        await PostgreSqlSessions.WaitForBlockedAsync(
            connection,
            applicationName: "cleaner-second",
            cancellationToken: Token
        );
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await ReleaseSqlAsync(gate, 282002);
        Assert.Equal(1, await firstCall);
        Assert.Equal(0, await secondCall);
        await using var fresh = Context(connection);
        Assert.Equal(2, await fresh.DeleteProcessedAsync("render", "exports", Cutoff, 10, token));
        Assert.Equal(
            pending.MessageId,
            (await fresh.Set<InboxRow>().AsNoTracking().SingleAsync(token)).MessageId
        );
        Assert.Single(await fresh.Set<HandledItem>().ToArrayAsync(token));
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
}
