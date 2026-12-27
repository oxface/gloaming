using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.Tests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.Tests;

public sealed class ProcessingTests(PostgreSqlFixture fixture)
{
    // A graceful host stop cancels the token while the handler base's save is blocked in
    // PostgreSQL. The statement is cancelled and the step's transaction rolls back without a
    // failure.
    [Fact]
    public async Task ProcessingStep_CancelledDuringABlockedSave_RollsBackUncharged()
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
        await PostgreSqlSessions.WaitForBlockedAsync(
            connection,
            waitEvent: "advisory",
            cancellationToken: Token
        );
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
    public async Task ProcessingStep_WhenAnEfHandlerReturnsAfterCancellation_RollsBackWithoutSavingAgain()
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

    // A volatile clock cannot bound the scan: the selection would read every delayed entry of the
    // subscription. The statement clock bounds it at the first delayed entry.
    [Fact]
    public async Task IdleSelection_OverADelayedBacklog_ReadsNoDelayedIndexEntries()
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
