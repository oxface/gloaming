using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class FailureRecoveryTests(PostgreSqlFixture postgres)
{
    internal static ServiceProvider RecoveryProvider(
        string connection,
        HandlerScenario handler,
        FailureScenario? policy = null,
        DbTransactionInterceptor? interceptor = null
    )
    {
        var services = Services(connection, handler);
        services.AddSingleton(policy ?? new FailureScenario());
        services.AddInboxFailurePolicy<InboxConsumer, ScenarioPolicy>();
        services.AddPostgresInboxDeadLetters<InboxConsumer>(Inbox);
        if (interceptor is not null)
            services.AddDbContext<InboxConsumer>(options => options.AddInterceptors(interceptor));

        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static async Task<DeadLetterRedriveResult> RetryAsync(
        ServiceProvider provider,
        IncomingMessage message,
        Guid receiptId,
        long revision
    )
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope
            .ServiceProvider.InboxDeadLetters<InboxConsumer>()
            .RetryAsync(
                "render",
                message.ProducerKey,
                message.MessageId,
                receiptId,
                revision,
                Token
            );
    }

    internal static async Task<InboxRow> ReadAsync(string connection, Guid messageId)
    {
        await using var database = Context(connection);
        return await database
            .Set<InboxRow>()
            .AsNoTracking()
            .SingleAsync(row => row.MessageId == messageId, Token);
    }

    [Fact]
    public async Task Delivery_RedrivenTwiceAcrossFreshProviders_KeepsItsCountsIdentityAndDeduplication()
    {
        string connection = await DatabaseAsync(postgres);
        var original = Message();
        var message = new IncomingMessage(
            original.MessageId,
            original.ProducerKey,
            original.MessageName,
            original.SchemaVersion,
            original.Payload,
            original.TenantKey,
            original.CorrelationId,
            original.CausationId,
            "00-12345678901234567890123456789012-1234567890123456-01",
            "proof=retained"
        );
        var handler = new HandlerScenario { OnHandle = SaveThenFail() };
        await using (var first = RecoveryProvider(connection, handler))
        {
            await ReceiveAsync(first, message);
            Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(first));
            var row = await ReadAsync(connection, message.MessageId);
            Assert.Equal(1, row.FailureCount);
            Assert.Null(row.DeadLetteredAt);
            Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(first));
        }

        await using var restarted = RecoveryProvider(connection, handler);
        await ReadyAsync(connection);
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(restarted));
        var stopped = await ReadAsync(connection, message.MessageId);
        Assert.Equal(2, stopped.FailureCount);
        Assert.Equal(2, stopped.FailuresSinceRedrive);
        Assert.Equal("review", stopped.LastFailureCode);
        Assert.NotNull(stopped.DeadLetteredAt);
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(restarted));
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(restarted, message));
        await Assert.ThrowsAsync<InboxMessageConflictException>(() =>
            ReceiveAsync(restarted, Message(message.MessageId, "{\"changed\":true}"))
        );
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await RetryAsync(restarted, message, stopped.ReceiptId, stopped.Revision)
        );
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await RetryAsync(restarted, message, stopped.ReceiptId, stopped.Revision)
        );
        var retried = await ReadAsync(connection, message.MessageId);
        Assert.Null(retried.DeadLetteredAt);
        Assert.Equal(0, retried.FailuresSinceRedrive);
        Assert.Equal(2, retried.FailureCount);
        Assert.Equal(1, retried.RedriveCount);
        Assert.NotNull(retried.LastRedrivenAt);

        // A different consumer decision after deployment can stop immediately; stale retry stays stale.
        var stop = new FailureScenario
        {
            Decide = _ => new FailureDecision.DeadLetter("permanent"),
        };
        await using var changed = RecoveryProvider(connection, handler, stop);
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(changed));
        var again = await ReadAsync(connection, message.MessageId);
        Assert.Equal(3, again.FailureCount);
        Assert.Equal(1, again.FailuresSinceRedrive);
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await RetryAsync(changed, message, stopped.ReceiptId, stopped.Revision)
        );
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await RetryAsync(changed, message, again.ReceiptId, again.Revision)
        );
        handler.OnHandle = null;
        Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(changed));
        var completed = await ReadAsync(connection, message.MessageId);
        Assert.Equal(6, completed.Revision);
        Assert.Equal(3, completed.FailureCount);
        Assert.Equal(0, completed.FailuresSinceRedrive);
        Assert.Equal(2, completed.RedriveCount);
        Assert.NotNull(completed.ProcessedAt);
        Assert.Equal("permanent", completed.LastFailureCode);
        Assert.Equal(stopped.ReceivedAt, completed.ReceivedAt);
        Assert.True(JsonElement.DeepEquals(message.Payload, completed.Payload));
        Assert.Equal(message.MessageName, completed.MessageName);
        Assert.Equal(message.SchemaVersion, completed.SchemaVersion);
        Assert.Equal(message.TenantKey, completed.TenantKey);
        Assert.Equal(message.CorrelationId, completed.CorrelationId);
        Assert.Equal(message.CausationId, completed.CausationId);
        Assert.Equal(message.TraceParent, completed.TraceParent);
        Assert.Equal(message.TraceState, completed.TraceState);
        Assert.Equal(InboxReceiveResult.AlreadyReceived, await ReceiveAsync(changed, message));
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await RetryAsync(changed, message, completed.ReceiptId, completed.Revision)
        );
        await using var read = Context(connection);
        Assert.Single(await read.Set<HandledItem>().ToArrayAsync(Token));
        Assert.Empty(await read.Set<OutboxRow>().ToArrayAsync(Token));
    }

    [Fact]
    public async Task DeliveryLock_DuringFailureAccounting_IsHeldWhileOtherDeliveriesAreProcessed()
    {
        string connection = await DatabaseAsync(postgres);
        var message = Message();
        var handler = new HandlerScenario { OnHandle = SaveThenFail() };
        var policy = new FailureScenario { Decide = _ => new FailureDecision.DeadLetter("review") };
        await using var provider = RecoveryProvider(connection, handler, policy);
        await ReceiveAsync(provider, message);
        await using var barrier = new NpgsqlConnection(connection);
        await barrier.OpenAsync(Token);
        await using (
            var install = new NpgsqlCommand(
                """
                SELECT pg_advisory_lock(180021);
                CREATE FUNCTION receiver.failure_barrier() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN PERFORM pg_advisory_xact_lock(180021); RETURN NEW; END; $$;
                CREATE TRIGGER failure_barrier BEFORE UPDATE ON receiver.inbox
                    FOR EACH ROW WHEN (NEW.failure_count > OLD.failure_count) EXECUTE FUNCTION receiver.failure_barrier();
                """,
                barrier
            )
        )
            await install.ExecuteNonQueryAsync(Token);

        var pending = ProcessAsync(provider);
        try
        {
            await PostgreSqlSessions.WaitForBlockedAsync(
                connection,
                waitEvent: "advisory",
                cancellationToken: Token
            );
            await using var read = Context(connection);
            Assert.Empty(await read.Set<HandledItem>().ToArrayAsync(Token));
            Assert.Empty(await read.Set<OutboxRow>().ToArrayAsync(Token));
            Assert.Equal(0, (await ReadAsync(connection, message.MessageId)).FailureCount);
            await using var inspection = provider.CreateAsyncScope();
            var deadLetters = inspection.ServiceProvider.InboxDeadLetters<InboxConsumer>();
            Assert.Null(
                await deadLetters
                    .GetAsync("render", "exports", message.MessageId, Token)
                    .WaitAsync(TimeSpan.FromSeconds(5), Token)
            );
            Assert.Empty(
                (
                    await deadLetters
                        .ListAsync("render", "exports", new(), Token)
                        .WaitAsync(TimeSpan.FromSeconds(5), Token)
                ).Items
            );
            await using var lockProbe = Context(connection);
            var blocked = await Assert.ThrowsAsync<PostgresException>(() =>
                lockProbe.Database.ExecuteSqlRawAsync(
                    "SELECT 1 FROM receiver.inbox FOR UPDATE NOWAIT",
                    Token
                )
            );
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
            Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(provider));
            // A row that is not dead-lettered is inapplicable; no authority to interrupt its processor.
            Assert.Equal(
                DeadLetterRedriveResult.NotApplied,
                await RetryAsync(
                    provider,
                    message,
                    (await ReadAsync(connection, message.MessageId)).ReceiptId,
                    0
                )
            );
            handler.OnHandle = null;
            var unrelated = Message();
            await ReceiveAsync(provider, unrelated);
            Assert.Equal(InboxProcessingResult.Processed, await ProcessAsync(provider));
            Assert.NotNull((await ReadAsync(connection, unrelated.MessageId)).ProcessedAt);
        }
        finally
        {
            await using var release = new NpgsqlCommand(
                "SELECT pg_advisory_unlock(180021)",
                barrier
            );
            await release.ExecuteNonQueryAsync(Token);
        }

        Assert.Equal(InboxProcessingResult.FailureRecorded, await pending);
        Assert.NotNull((await ReadAsync(connection, message.MessageId)).DeadLetteredAt);
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(provider));
    }

    [Fact]
    public async Task InboxRedrive_CompetingAtOneRevision_IsAppliedOnce()
    {
        string connection = await DatabaseAsync(postgres);
        var message = Message();
        await using var provider = RecoveryProvider(
            connection,
            new HandlerScenario { OnHandle = SaveThenFail() },
            new FailureScenario { Decide = _ => new FailureDecision.DeadLetter("review") }
        );
        await ReceiveAsync(provider, message);
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        var stopped = await ReadAsync(connection, message.MessageId);
        await using var owner = Context(connection);
        await using var transaction = await owner.Database.BeginTransactionAsync(Token);
        await owner.Database.ExecuteSqlRawAsync("SELECT 1 FROM receiver.inbox FOR UPDATE", Token);
        var first = RetryAsync(provider, message, stopped.ReceiptId, stopped.Revision);
        var second = RetryAsync(provider, message, stopped.ReceiptId, stopped.Revision);
        await PostgreSqlSessions.WaitForBlockedAsync(
            connection,
            count: 2,
            cancellationToken: Token
        );
        Assert.Equal(InboxProcessingResult.NoWork, await ProcessAsync(provider));
        await transaction.CommitAsync(Token);
        var results = await Task.WhenAll(first, second);
        Assert.Equal(1, results.Count(result => result == DeadLetterRedriveResult.Redriven));
        Assert.Equal(1, results.Count(result => result == DeadLetterRedriveResult.NotApplied));
        var retried = await ReadAsync(connection, message.MessageId);
        Assert.Equal(stopped.Revision + 1, retried.Revision);
        Assert.Equal(1, retried.RedriveCount);
    }

    // The shared storage suite proves that a negative delay is refused.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task InboxRetryDelay_OfZeroOrOneMicrosecond_IsAdmittedAndElapsesBeforeTheNextAttempt(
        long microseconds
    )
    {
        var delay = TimeSpan.FromMicroseconds(microseconds);
        string connection = await DatabaseAsync(postgres);
        var policy = new FailureScenario
        {
            Decide = _ => new FailureDecision.RetryAfter(delay, "transient"),
        };
        await using var provider = RecoveryProvider(
            connection,
            new HandlerScenario { OnHandle = SaveThenFail() },
            policy
        );
        var message = Message();
        await ReceiveAsync(provider, message);

        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        var retried = await ReadAsync(connection, message.MessageId);
        Assert.Equal(1, retried.FailureCount);
        Assert.Equal("transient", retried.LastFailureCode);
        Assert.Null(retried.DeadLetteredAt);
        // Both admitted delays have elapsed, so the next attempt selects the delivery again.
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        Assert.Equal(2, (await ReadAsync(connection, message.MessageId)).FailureCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessingStep_CommitResponseIsLost_KeepsTheCommittedOutcomeAndRecordsNothingMore(
        bool handlerFails
    )
    {
        string connection = await DatabaseAsync(postgres);
        var handler = new HandlerScenario { OnHandle = handlerFails ? SaveThenFail() : null };
        var message = Message();
        await using (var intake = Provider(connection))
            await ReceiveAsync(intake, message);

        await using var provider = RecoveryProvider(
            connection,
            handler,
            new FailureScenario { Decide = _ => new FailureDecision.DeadLetter("review") },
            new LostCommitResponse()
        );
        // The commit is the caller's, so its lost response reaches the caller unchanged.
        await Assert.ThrowsAsync<IOException>(() => ProcessAsync(provider));

        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(1, row.Revision);
        Assert.Equal(handlerFails ? 1 : 0, row.FailureCount);
        Assert.Equal(handlerFails, row.DeadLetteredAt is not null);
        Assert.Equal(!handlerFails, row.ProcessedAt is not null);
        await using var read = Context(connection);
        Assert.Equal(handlerFails ? 0 : 1, await read.Set<HandledItem>().CountAsync(Token));
    }

    [Fact]
    public async Task InboxRedriveArgumentOrFailurePolicy_InvalidOrRegisteredTwice_IsRejected()
    {
        string connection = await DatabaseAsync(postgres);
        var services = Services(connection);
        services.AddInboxFailurePolicy<InboxConsumer, ScenarioPolicy>();
        Assert.Throws<InvalidOperationException>(() =>
            services.AddInboxFailurePolicy<InboxConsumer, ScenarioPolicy>()
        );
        await using var provider = RecoveryProvider(connection, new HandlerScenario());
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<InboxConsumer>();
        var recovery = scope.ServiceProvider.GetRequiredService<IInboxDeadLetters<InboxConsumer>>();
        await using var owned = await database.Database.BeginTransactionAsync(Token);
        var transaction = owned.GetDbTransaction();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            recovery.RetryAsync(
                transaction,
                "render",
                "exports",
                Guid.Empty,
                Guid.NewGuid(),
                0,
                Token
            )
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            recovery.RetryAsync(
                transaction,
                "render",
                "exports",
                Guid.NewGuid(),
                Guid.NewGuid(),
                -1,
                Token
            )
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            recovery.RetryAsync(
                transaction,
                "render",
                "exports",
                Guid.NewGuid(),
                Guid.Empty,
                0,
                Token
            )
        );
    }

    // Terminating the old attempt's backend releases the delivery's row lock; the successor
    // then completes or dead-letters it, and the old attempt, released afterwards, can change
    // neither outcome.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminatedAttempt_ResumingAfterItsSuccessor_LeavesTheSuccessorsOutcomeUnchanged(
        bool successorFails
    )
    {
        string connection = await DatabaseAsync(postgres);
        var entered = new TaskCompletionSource<int>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new HandlerScenario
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
                if (successorFails)
                    throw new IOException("obsolete attempt failed");
            },
        };
        await using var provider = RecoveryProvider(
            connection,
            handler,
            new FailureScenario { Decide = _ => new FailureDecision.DeadLetter("new-attempt") }
        );
        var message = Message();
        await ReceiveAsync(provider, message);
        var old = ProcessAsync(provider);
        int pid = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        InboxRow? successor = null;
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
            handler.OnHandle = successorFails ? SaveThenFail() : null;
            Assert.Equal(
                successorFails
                    ? InboxProcessingResult.FailureRecorded
                    : InboxProcessingResult.Processed,
                await ProcessAsync(provider).WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            successor = await ReadAsync(connection, message.MessageId);
        }
        finally
        {
            release.TrySetResult();
        }

        // The old attempt's connection is gone, so its completion or its failure accounting
        // fails and nothing it does reaches the row.
        var obsolete = await Assert.ThrowsAsync<InboxFailureAccountingException>(() => old);
        Assert.Equal(message.MessageId, obsolete.MessageId);
        if (successorFails)
            Assert.IsType<IOException>(obsolete.ProcessingFailure);
        else
            Assert.IsAssignableFrom<NpgsqlException>(obsolete.ProcessingFailure);
        var retained = await ReadAsync(connection, message.MessageId);
        Assert.Equal(successor!.Revision, retained.Revision);
        Assert.Equal(successor.AvailableAt, retained.AvailableAt);
        Assert.Equal(successor.ProcessedAt, retained.ProcessedAt);
        Assert.Equal(successor.DeadLetteredAt, retained.DeadLetteredAt);
        Assert.Equal(successorFails ? "new-attempt" : null, retained.LastFailureCode);
        Assert.Equal(successorFails ? 1 : 0, retained.FailureCount);
        Assert.Equal(1, retained.Revision);
        await using var read = Context(connection);
        Assert.Equal(successorFails ? 0 : 1, await read.Set<HandledItem>().CountAsync(Token));
    }

    [Fact]
    public async Task InboxRedrive_RefusedByTheDatabase_LeavesTheDeadLetterRedrivable()
    {
        string connection = await DatabaseAsync(postgres);
        var handler = new HandlerScenario { OnHandle = SaveThenFail() };
        await using var provider = RecoveryProvider(
            connection,
            handler,
            new FailureScenario { Decide = _ => new FailureDecision.DeadLetter("review") }
        );
        var message = Message();
        await ReceiveAsync(provider, message);
        Assert.Equal(InboxProcessingResult.FailureRecorded, await ProcessAsync(provider));
        var stopped = await ReadAsync(connection, message.MessageId);
        await SqlAsync(
            connection,
            "ALTER TABLE receiver.inbox ADD CONSTRAINT reject_redrive CHECK (redrive_count = 0)"
        );
        var rejected = await Assert.ThrowsAsync<PostgresException>(() =>
            RetryAsync(provider, message, stopped.ReceiptId, stopped.Revision)
        );
        Assert.Equal("reject_redrive", rejected.ConstraintName);
        var unchanged = await ReadAsync(connection, message.MessageId);
        Assert.Equal(stopped.Revision, unchanged.Revision);
        Assert.Equal(stopped.DeadLetteredAt, unchanged.DeadLetteredAt);
        Assert.Equal(1, unchanged.FailuresSinceRedrive);
        Assert.Equal(0, unchanged.RedriveCount);
        await SqlAsync(connection, "ALTER TABLE receiver.inbox DROP CONSTRAINT reject_redrive");
        Assert.Equal(
            DeadLetterRedriveResult.Redriven,
            await RetryAsync(provider, message, stopped.ReceiptId, stopped.Revision)
        );

        var retried = await ReadAsync(connection, message.MessageId);
        Assert.Equal(stopped.Revision + 1, retried.Revision);
        Assert.Equal(1, retried.FailureCount);
        Assert.Equal(0, retried.FailuresSinceRedrive);
        Assert.Equal(1, retried.RedriveCount);
        Assert.Null(retried.DeadLetteredAt);
    }

    // No local work ran before an unreadable row's accounting, so it has no savepoint rollback.
    [Fact]
    public async Task UnreadableDelivery_WhenAccountingFails_KeepsTheProcessingErrorAndStaysUncharged()
    {
        string connection = await DatabaseAsync(postgres);
        var message = Message();
        await using (var intake = Provider(connection))
            await ReceiveAsync(intake, message);
        await SqlAsync(connection, "UPDATE receiver.inbox SET correlation_id = ''");
        await SqlAsync(
            connection,
            "ALTER TABLE receiver.inbox ADD CONSTRAINT reject_accounting CHECK (failure_count = 0)"
        );

        await using var provider = RecoveryProvider(
            connection,
            new HandlerScenario
            {
                OnHandle = (_, _, _) => throw new InvalidOperationException("handler must not run"),
            },
            new FailureScenario
            {
                Decide = _ => throw new InvalidOperationException("policy must not run"),
            }
        );
        var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
            ProcessAsync(provider)
        );
        Assert.Equal("render", failure.SubscriptionKey);
        Assert.Equal(message.ProducerKey, failure.ProducerKey);
        Assert.Equal(message.MessageId, failure.MessageId);
        Assert.IsType<ArgumentException>(failure.ProcessingFailure);
        Assert.Same(failure.ProcessingFailure, failure.InnerException);
        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(0, row.FailureCount);
        Assert.Equal(0, row.FailuresSinceRedrive);
        Assert.Equal(0, row.Revision);
        Assert.Null(row.DeadLetteredAt);
        Assert.Null(row.ProcessedAt);
        Assert.Equal("", row.CorrelationId);
    }

    // Cancellation after the statement that locks and reads the delivery, before decoding, must
    // not charge the unreadable row. That raw statement bypasses EF command interceptors, so
    // the test observes it through Npgsql's activity.
    [Fact]
    public async Task UnreadableDelivery_CancelledAfterSelection_StaysUncharged()
    {
        string connection = await DatabaseAsync(postgres);
        var message = Message();
        await using (var intake = Provider(connection))
            await ReceiveAsync(intake, message);
        await SqlAsync(connection, "UPDATE receiver.inbox SET correlation_id = ''");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var statements = new PostgresStatements(connection, text =>
        {
            if (text.Contains("FOR UPDATE SKIP LOCKED", StringComparison.Ordinal))
                cancellation.Cancel();
        });
        await using var provider = Provider(connection);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessAsync(provider, cancellation.Token)
        );

        var row = await ReadAsync(connection, message.MessageId);
        Assert.Equal(0, row.FailureCount);
        Assert.Equal(0, row.Revision);
        Assert.Null(row.DeadLetteredAt);
        Assert.Null(row.ProcessedAt);
    }

    private sealed class LostCommitResponse : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => throw new IOException("simulated response loss after actual PostgreSQL commit");
    }
}
