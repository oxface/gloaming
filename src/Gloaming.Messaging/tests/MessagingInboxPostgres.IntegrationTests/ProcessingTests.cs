using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class ProcessingTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task HandlerEffectsReplyAndCompletionCommitTogether()
    {
        string connection = await DatabaseAsync(fixture);
        var scenario = new HandlerScenario { Reply = true };
        await using var provider = Provider(connection, scenario);
        var message = Message();
        await ReceiveAsync(provider, message);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var fresh = Context(connection);
        Assert.Equal(message.MessageId, (await fresh.Set<HandledItem>().SingleAsync(Token)).Id);
        Assert.NotNull((await fresh.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
        var reply = await fresh.Set<OutboxRow>().SingleAsync(Token);
        Assert.Equal(message.CorrelationId, reply.CorrelationId);
        Assert.Equal(message.MessageId.ToString(), reply.CausationId);
        Assert.Equal(message.TenantKey, reply.TenantKey);
    }

    [Theory]
    [InlineData("handler")]
    [InlineData("save")]
    [InlineData("completion")]
    public async Task FailureRollsBackLocalSqlAndReplyThenDefersWithoutBlockingOtherWork(
        string fault
    )
    {
        string connection = await DatabaseAsync(fixture);
        var scenario = new HandlerScenario { Reply = true };
        var failed = Message();
        if (fault == "handler")
            scenario.OnHandle = async (database, message, token) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                // Exercise rollback of already executed EF SQL, not just untracked proposals.
                await database.SaveChangesAsync(token);
                throw new IOException("handler failed after an earlier save");
            };
        if (fault == "save")
            await SqlAsync(
                connection,
                "ALTER TABLE receiver.handled ADD CONSTRAINT proof_save CHECK (\"Value\" > 7)"
            );
        if (fault == "completion")
            await SqlAsync(
                connection,
                "ALTER TABLE receiver.inbox ADD CONSTRAINT proof_completion CHECK (processed_at IS NULL)"
            );
        await using var provider = Provider(connection, scenario);
        await ReceiveAsync(provider, failed);
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        await using (var read = Context(connection))
        {
            Assert.Empty(await read.Set<HandledItem>().ToArrayAsync(Token));
            Assert.Empty(await read.Set<OutboxRow>().ToArrayAsync(Token));
            var row = await read.Set<InboxRow>().SingleAsync(Token);
            Assert.Null(row.ProcessedAt);
            Assert.True(row.AvailableAt > row.ReceivedAt);
            Assert.Equal(1, row.FailureCount);
            Assert.Equal(1, row.FailuresSinceRedrive);
            Assert.Equal(1, row.Revision);
            Assert.NotNull(row.LastFailedAt);
            Assert.Equal("processing-failed", row.LastFailureCode);
            Assert.Null(row.DeadLetteredAt);
        }
        scenario.OnHandle = null;
        if (fault == "save")
            await SqlAsync(connection, "ALTER TABLE receiver.handled DROP CONSTRAINT proof_save");
        if (fault == "completion")
            await SqlAsync(
                connection,
                "ALTER TABLE receiver.inbox DROP CONSTRAINT proof_completion"
            );
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(provider));
        var another = Message();
        await ReceiveAsync(provider, another);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await ReadyAsync(connection);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var recovered = Context(connection);
        Assert.Equal(2, await recovered.Set<HandledItem>().CountAsync(Token));
        Assert.Equal(2, await recovered.Set<OutboxRow>().CountAsync(Token));
        Assert.Equal(
            2,
            await recovered.Set<InboxRow>().CountAsync(row => row.ProcessedAt != null, Token)
        );
        Assert.Equal(3, scenario.Contexts.Distinct().Count());
    }

    // A graceful host stop cancels the token while the handler base's save is blocked in
    // PostgreSQL. The statement is cancelled and the step's transaction rolls back without a
    // failure.
    [Fact]
    public async Task CancellationDuringTheHandlersBlockedSaveRollsBackWithoutAFailure()
    {
        string connection = await DatabaseAsync(fixture);
        await SqlAsync(
            connection,
            """
            CREATE FUNCTION receiver.hold_handled() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock(310044);
                RETURN NEW;
            END; $$;
            CREATE TRIGGER hold_handled BEFORE INSERT ON receiver.handled FOR EACH ROW
                EXECUTE FUNCTION receiver.hold_handled();
            """
        );
        await using var holder = new NpgsqlConnection(connection);
        await holder.OpenAsync(Token);
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(310044)", holder))
            await hold.ExecuteNonQueryAsync(Token);
        await using var provider = Provider(connection);
        await ReceiveAsync(provider, Message());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var processing = ProcessAsync(provider, cancel.Token);
        await WaitAsync(async () =>
        {
            await using var observer = new NpgsqlConnection(connection);
            await observer.OpenAsync(Token);
            await using var blocked = new NpgsqlCommand(
                """
                SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid
                WHERE a.datname = current_database() AND l.locktype = 'advisory' AND NOT l.granted
                """,
                observer
            );
            return (long)(await blocked.ExecuteScalarAsync(Token))! == 1;
        });
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
        await using (var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(310044)", holder))
            await unlock.ExecuteNonQueryAsync(Token);
        await using (var observer = Context(connection))
        {
            var pending = await observer.Set<InboxRow>().SingleAsync(Token);
            Assert.Null(pending.ProcessedAt);
            Assert.Equal(0, pending.Revision);
            Assert.Equal(0, pending.FailureCount);
            Assert.Empty(await observer.Set<HandledItem>().ToArrayAsync(Token));
        }

        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var recovered = Context(connection);
        Assert.Single(await recovered.Set<HandledItem>().ToArrayAsync(Token));
        Assert.Equal(0, (await recovered.Set<InboxRow>().SingleAsync(Token)).FailureCount);
    }

    [Fact]
    public async Task HandlerReturningNormallyAfterCancellationRollsBackBeforeTheHandlerSaves()
    {
        string connection = await DatabaseAsync(fixture);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        int savesAfterCancellation = 0;
        // The handler saves, cancellation arrives, and the handler returns normally. Rollback
        // must not depend on EF or Npgsql observing the token at the handler base's save.
        var scenario = new HandlerScenario
        {
            OnHandle = async (database, message, token) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                await database.SaveChangesAsync(token);
                await cancel.CancelAsync();
                database.SavingChanges += (_, _) =>
                    Interlocked.Increment(ref savesAfterCancellation);
            },
        };
        await using var provider = Provider(connection, scenario);
        await ReceiveAsync(provider, Message());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessAsync(provider, cancel.Token)
        );
        Assert.Equal(0, savesAfterCancellation);
        await using (var observer = Context(connection))
        {
            var pending = await observer.Set<InboxRow>().SingleAsync(Token);
            Assert.Null(pending.ProcessedAt);
            Assert.Null(pending.DeadLetteredAt);
            Assert.Equal(0, pending.Revision);
            Assert.Equal(0, pending.FailureCount);
            Assert.Empty(await observer.Set<HandledItem>().ToArrayAsync(Token));
            Assert.Empty(await observer.Set<OutboxRow>().ToArrayAsync(Token));
        }
        scenario.OnHandle = null;
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var recovered = Context(connection);
        var processed = await recovered.Set<InboxRow>().SingleAsync(Token);
        Assert.NotNull(processed.ProcessedAt);
        Assert.Equal(0, processed.FailureCount);
        Assert.Single(await recovered.Set<HandledItem>().ToArrayAsync(Token));
        Assert.Empty(await recovered.Set<OutboxRow>().ToArrayAsync(Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandlerThatEndsTheProcessorTransactionFailsAccountingAndLeavesTheDeliveryPending(
        bool commit
    )
    {
        string connection = await DatabaseAsync(fixture);
        var scenario = new HandlerScenario
        {
            OnHandle = async (database, message, token) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                await database.SaveChangesAsync(token);
                if (commit)
                    await database.Database.CommitTransactionAsync(token);
                else
                    await database.Database.RollbackTransactionAsync(token);
            },
        };
        await using var provider = Provider(connection, scenario);
        var message = Message();
        await ReceiveAsync(provider, message);
        // The association check fails the attempt; the savepoint went with the handler's
        // transaction, so accounting fails too and the worker stops on the typed exception.
        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            ProcessAsync(provider)
        );
        Assert.Equal(message.MessageId, failure.MessageId);
        var association = Assert.IsType<InvalidOperationException>(failure.ProcessingFailure);
        Assert.Equal(
            "Inbox handlers must retain the processing step's transaction.",
            association.Message
        );
        await using var observer = Context(connection);
        var row = await observer.Set<InboxRow>().SingleAsync(Token);
        Assert.Null(row.ProcessedAt);
        Assert.Null(row.DeadLetteredAt);
        Assert.Equal(0, row.Revision);
        Assert.Equal(0, row.FailureCount);
        // Whatever the handler committed itself stays committed.
        Assert.Equal(commit ? 1 : 0, await observer.Set<HandledItem>().CountAsync(Token));
    }

    // A volatile clock can't bound an index scan, so an idle selection over delayed deliveries
    // used to read every pending entry of the subscription. The statement clock bounds it.
    [Fact]
    public async Task IdleSelectionOverADelayedBacklogReadsNoDelayedIndexEntries()
    {
        string connection = await DatabaseAsync(fixture);
        await SqlAsync(
            connection,
            """
            INSERT INTO receiver.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, available_at)
            SELECT 'render', 'exports', gen_random_uuid(), 'exports.render', 2, '{}'::jsonb,
                clock_timestamp() + interval '1 hour' + g * interval '1 millisecond'
            FROM generate_series(1, 2000) AS g;
            ANALYZE receiver.inbox;
            """
        );
        using var statements = new PostgresStatements(connection);
        await using (var provider = Provider(connection))
            Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(provider));

        var plan = await PostgresStatements.PlanAsync(
            connection,
            statements.Sent("FOR UPDATE SKIP LOCKED"),
            new Dictionary<string, object> { ["subscription"] = "render" },
            Token
        );
        var scan = Assert.Single(plan, node => node.Index is not null);
        Assert.EndsWith(
            "ON receiver.inbox USING btree (subscription_key, available_at, received_at) WHERE ((processed_at IS NULL) AND (dead_lettered_at IS NULL))",
            scan.IndexDefinition
        );
        Assert.Equal(0, scan.RowsRemovedByFilter);
        Assert.Contains("available_at <=", scan.IndexCondition, StringComparison.Ordinal);
    }
}
