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

    [Fact]
    public async Task CompetingProcessorsSkipTheLockedDeliveryAndCanHandleAnotherRow()
    {
        string connection = await DatabaseAsync(fixture);
        var first = Message();
        var second = Message();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scenario = new HandlerScenario
        {
            OnHandle = async (database, message, token) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                if (message.MessageId == first.MessageId)
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(token);
                }
            },
        };
        await using var provider = Provider(connection, scenario);
        await ReceiveAsync(provider, first);
        var pending = ProcessAsync(provider);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        try
        {
            Assert.Equal(
                InboxProcessingResult.NoWork,
                await ProcessAsync(provider).WaitAsync(TimeSpan.FromSeconds(5), Token)
            );
            await ReceiveAsync(provider, second);
            Assert.Equal(
                InboxProcessingResult.Processed,
                await ProcessAsync(provider).WaitAsync(TimeSpan.FromSeconds(5), Token)
            );
            await using var observer = Context(connection);
            Assert.Equal(
                second.MessageId,
                (await observer.Set<HandledItem>().SingleAsync(Token)).Id
            );
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Equal(InboxProcessingResult.Processed, await pending);
        await using var fresh = Context(connection);
        Assert.Equal(2, await fresh.Set<HandledItem>().CountAsync(Token));
        Assert.Equal(
            2,
            await fresh.Set<InboxRow>().CountAsync(row => row.ProcessedAt != null, Token)
        );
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

    [Fact]
    public async Task CancellationRollsBackAnEarlierSaveAndFreshProcessingRecovers()
    {
        string connection = await DatabaseAsync(fixture);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scenario = new HandlerScenario
        {
            OnHandle = async (database, message, token) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                await database.SaveChangesAsync(token);
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
        };
        await using var provider = Provider(connection, scenario);
        await ReceiveAsync(provider, Message());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var processing = ProcessAsync(provider, cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
        await using (var observer = Context(connection))
        {
            Assert.Empty(await observer.Set<HandledItem>().ToArrayAsync(Token));
            Assert.Null((await observer.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
        }
        scenario.OnHandle = null;
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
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

    [Fact]
    public async Task TerminatedConnectionReleasesTheLockAndOldAttemptCannotUndoSuccessorCompletion()
    {
        string connection = await DatabaseAsync(fixture);
        var entered = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scenario = new HandlerScenario
        {
            OnHandle = async (database, message, token) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                await database.SaveChangesAsync(token);
                await using var command = database.Database.GetDbConnection().CreateCommand();
                command.Transaction = database.Database.CurrentTransaction!.GetDbTransaction();
                command.CommandText = "SELECT pg_backend_pid()";
                entered.SetResult((int)(await command.ExecuteScalarAsync(token))!);
                await release.Task.WaitAsync(token);
            },
        };
        await using var provider = Provider(connection, scenario);
        await ReceiveAsync(provider, Message());
        DateTimeOffset originalAvailability;
        await using (var initial = Context(connection))
            originalAvailability = (await initial.Set<InboxRow>().SingleAsync(Token)).AvailableAt;
        var old = ProcessAsync(provider);
        int pid = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        try
        {
            await using var control = new NpgsqlConnection(connection);
            await control.OpenAsync(Token);
            // pg_terminate_backend only signals by default and returns before the backend has
            // exited, while its transaction still holds the delivery's row lock; the successor
            // would then skip the row and find no work. With a timeout it waits until the
            // backend has exited, after its transaction has been rolled back.
            await using var kill = new NpgsqlCommand(
                "SELECT pg_terminate_backend(@pid, 10000)",
                control
            );
            kill.Parameters.AddWithValue("pid", pid);
            Assert.Equal(true, await kill.ExecuteScalarAsync(Token));
            scenario.OnHandle = null;
            Assert.Equal(
                InboxProcessingResult.Processed,
                await ProcessAsync(provider).WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
        }
        finally
        {
            release.TrySetResult();
        }
        await Assert.ThrowsAnyAsync<Exception>(() => old);
        await using var fresh = Context(connection);
        Assert.Single(await fresh.Set<HandledItem>().ToArrayAsync(Token));
        var retained = await fresh.Set<InboxRow>().SingleAsync(Token);
        Assert.NotNull(retained.ProcessedAt);
        Assert.Equal(originalAvailability, retained.AvailableAt);
        Assert.Equal(0, retained.FailureCount);
        Assert.Equal(1, retained.Revision);
    }

    [Fact]
    public async Task DifferentDeliveriesStillObeyBusinessConcurrencyAndLosingCompletionRollsBack()
    {
        string connection = await DatabaseAsync(fixture);
        Guid id = Guid.NewGuid();
        await using (var seed = Context(connection))
        {
            seed.Add(
                new SharedState
                {
                    Id = id,
                    Version = 1,
                    Value = 2,
                }
            );
            await seed.SaveChangesAsync(Token);
        }
        var firstLoaded = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var bothLoaded = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var winnerDone = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int arrivals = 0;
        var scenario = new HandlerScenario
        {
            Reply = true,
            OnHandle = async (database, _, token) =>
            {
                var state = await database.Set<SharedState>().SingleAsync(token);
                state.Value--;
                state.Version++;
                if (Interlocked.Increment(ref arrivals) == 1)
                {
                    firstLoaded.SetResult();
                    await bothLoaded.Task.WaitAsync(token);
                }
                else
                {
                    bothLoaded.SetResult();
                    await winnerDone.Task.WaitAsync(token);
                }
            },
        };
        await using var provider = Provider(connection, scenario);
        await ReceiveAsync(provider, Message());
        await ReceiveAsync(provider, Message());
        var winning = ProcessAsync(provider);
        await firstLoaded.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        var losing = ProcessAsync(provider);
        try
        {
            Assert.Equal(
                InboxProcessingResult.Processed,
                await winning.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
        }
        finally
        {
            winnerDone.TrySetResult();
        }
        Assert.Equal(InboxProcessingResult.FailureRecorded, await losing);
        await using var fresh = Context(connection);
        Assert.Equal(1, (await fresh.Set<SharedState>().SingleAsync(Token)).Value);
        Assert.Single(await fresh.Set<OutboxRow>().ToArrayAsync(Token));
        Assert.Equal(
            1,
            await fresh.Set<InboxRow>().CountAsync(row => row.ProcessedAt != null, Token)
        );
        scenario.OnHandle = async (database, _, token) =>
        {
            var state = await database.Set<SharedState>().SingleAsync(token);
            state.Value--;
            state.Version++;
        };
        await ReadyAsync(connection);
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
        await using var recovered = Context(connection);
        Assert.Equal(0, (await recovered.Set<SharedState>().SingleAsync(Token)).Value);
        Assert.Equal(2, await recovered.Set<OutboxRow>().CountAsync(Token));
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
