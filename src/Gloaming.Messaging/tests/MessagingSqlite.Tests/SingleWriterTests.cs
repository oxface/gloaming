using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

// What one database writer means for the stores, and what the package refuses because SQLite would
// change it. Each proof uses its own database file.
public sealed class SingleWriterTests : IAsyncLifetime
{
    private const string Subscription = "billing";

    private static readonly SqliteInbox<SingleWriterTests> Inbox = new(SqliteBilling.Inbox);
    private static readonly SqliteOutbox<SingleWriterTests> Outbox = new(SqliteBilling.Outbox);

    private readonly string connection = SqliteBilling.NewDatabase();
    private readonly List<SqliteConnection> opened = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var setup = await OpenAsync();
        await ExecuteAsync(setup, SqliteBilling.Ddl);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var each in opened)
            await each.DisposeAsync();
        SqliteBilling.DeleteDatabase(connection);
    }

    // The step's first statement takes the write lock, even in a deferred transaction, so the
    // delivery stays exclusive while the handler runs and every other writer waits. Without it the
    // competing write commits and the step's later write must upgrade a stale read.
    [Fact]
    public async Task AProcessingStepBlocksEveryOtherWriterWhileItsHandlerRuns()
    {
        await ReceiveAsync(Incoming());
        var caller = await OpenAsync();
        var handler = new GatedHandler();
        await using var transaction = caller.BeginTransaction(deferred: true);
        var step = new SqliteInboxProcessor<SingleWriterTests>(
            SqliteBilling.Inbox,
            new(TimeSpan.Zero)
        ).ProcessNextAsync(transaction, Subscription, handler, Token);
        try
        {
            await handler.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);

            var competitor = await OpenAsync(timeoutSeconds: 1);
            var busy = await Assert.ThrowsAsync<SqliteException>(() =>
                ExecuteAsync(competitor, "INSERT INTO \"invoices\" (id) VALUES ('competitor')")
            );
            Assert.Equal(5, busy.SqliteErrorCode);
        }
        finally
        {
            handler.Release();
        }

        Assert.Equal(InboxProcessingResult.Processed, await step);
        await transaction.CommitAsync(Token);
        await ExecuteAsync(await OpenAsync(), "INSERT INTO \"invoices\" (id) VALUES ('after')");
    }

    // SQLite cannot upgrade a deferred transaction's read to a write once another connection has
    // committed since the read: the enqueue fails closed with SQLITE_BUSY_SNAPSHOT and writes
    // nothing. Without the concurrent commit the same caller enqueues.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeferredCallerThatReadBeforeAnotherCommitCannotEnqueue(bool concurrentCommit)
    {
        var caller = await OpenAsync(timeoutSeconds: 1);
        await using var transaction = caller.BeginTransaction(deferred: true);
        await using (var read = caller.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT count(*) FROM \"invoices\"";
            Assert.Equal(0L, await read.ExecuteScalarAsync(Token));
        }

        if (concurrentCommit)
            await ExecuteAsync(await OpenAsync(), "INSERT INTO \"invoices\" (id) VALUES ('other')");

        var message = new OutgoingMessage(
            Guid.NewGuid(),
            "billing.invoiced",
            "billing.invoiced",
            1,
            JsonSerializer.SerializeToElement(new { amount = 7 })
        );
        if (concurrentCommit)
        {
            var busy = await Assert.ThrowsAsync<SqliteException>(() =>
                Outbox.EnqueueAsync(transaction, message, Token)
            );
            Assert.Equal((5, 517), (busy.SqliteErrorCode, busy.SqliteExtendedErrorCode));
            await transaction.RollbackAsync(Token);
        }
        else
        {
            await Outbox.EnqueueAsync(transaction, message, Token);
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(
            concurrentCommit ? 0L : 1L,
            await CountAsync("\"main\".\"billing\"\"outbox\"")
        );
    }

    // Microsoft.Data.Sqlite stores an unpaired surrogate as U+FFFD, so two different keys would
    // become one. The package refuses such keys before any SQL (a dispatcher's route keys already at
    // registration), and fails a failure code with one at its accounting statement, as Npgsql's
    // strict UTF-8 does.
    [Fact]
    public async Task TextThatSqliteWouldChangeIsRefusedBeforeAnyWrite()
    {
        var caller = await OpenAsync();
        await using (var transaction = caller.BeginTransaction(deferred: true))
        {
            await Assert.ThrowsAsync<ArgumentException>("subscriptionKey", () =>
                Inbox.ReceiveAsync(transaction, "billing\uD800", Incoming(), Token)
            );
            await Assert.ThrowsAsync<ArgumentException>("subscriptionKey", () =>
                new SqliteInboxProcessor<SingleWriterTests>(
                    SqliteBilling.Inbox,
                    new(TimeSpan.Zero)
                ).ProcessNextAsync(transaction, "billing\uDC00", new GatedHandler(), Token)
            );
            Assert.Throws<ArgumentException>("options", () =>
                new SqliteOutboxDispatcher<SingleWriterTests>(
                    SqliteBilling.Outbox,
                    new RefusingPublisher(),
                    new(TimeSpan.FromSeconds(30), TimeSpan.Zero) { RouteKeys = ["billing\uDC00"] }
                )
            );
            Assert.Throws<ArgumentException>("options", () =>
                new ServiceCollection().AddSqliteOutboxDispatcher<
                    SingleWriterTests,
                    RefusingPublisher
                >(
                    SqliteBilling.Outbox,
                    new(TimeSpan.FromSeconds(30), TimeSpan.Zero) { RouteKeys = ["billing\uDC00"] }
                )
            );

            // Nothing ran: the deferred transaction never took the write lock.
            var competitor = await OpenAsync(timeoutSeconds: 1);
            await ExecuteAsync(competitor, "INSERT INTO \"invoices\" (id) VALUES ('free')");
            await transaction.CommitAsync(Token);
        }

        await ReceiveAsync(Incoming());
        await using (var transaction = caller.BeginTransaction())
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                new SqliteInboxProcessor<SingleWriterTests>(
                    SqliteBilling.Inbox,
                    new(TimeSpan.Zero),
                    _ => new CodePolicy("billing.failed\uD800")
                ).ProcessNextAsync(transaction, Subscription, new GatedHandler(fails: true), Token)
            );
            Assert.IsType<ArgumentException>(failure.AccountingFailure);
        }

        Assert.Equal(
            1L,
            await CountAsync(
                "\"main\".\"billing_inbox\"",
                "failure_count = 0 AND processed_at IS NULL"
            )
        );
    }

    // A retained row that current admission rejects is dead-lettered under the hold the store
    // already has, with the fixed technical code, and never reaches a publisher or handler.
    [Fact]
    public async Task UnreadableRetainedEnvelopesAreDeadLetteredWithoutReachingConsumerCode()
    {
        var setup = await OpenAsync();
        string tooLong = new('n', 300);
        await ExecuteAsync(
            setup,
            $"""
            INSERT INTO "main"."billing""outbox" (message_id, destination, message_name, schema_version, payload, attempts)
            VALUES ('{Guid.NewGuid():D}', 'billing.invoiced', '{tooLong}', 1, '{"{}"}', 0);
            INSERT INTO "main"."billing_inbox" (subscription_key, producer_key, message_id, receipt_id, message_name, schema_version, payload)
            VALUES ('{Subscription}', 'orders', '{Guid.NewGuid():D}', '{Guid.NewGuid():D}', '{tooLong}', 1, '{"{}"}');
            """
        );

        var dispatcher = new SqliteOutboxDispatcher<SingleWriterTests>(
            SqliteBilling.Outbox,
            new RefusingPublisher(),
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
        );
        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(await OpenAsync(), Token)
        );

        var caller = await OpenAsync();
        await using (var transaction = caller.BeginTransaction(deferred: true))
        {
            Assert.Equal(
                InboxProcessingResult.FailureRecorded,
                await new SqliteInboxProcessor<SingleWriterTests>(
                    SqliteBilling.Inbox,
                    new(TimeSpan.Zero)
                ).ProcessNextAsync(transaction, Subscription, new GatedHandler(), Token)
            );
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(
            1L,
            await CountAsync(
                "\"main\".\"billing\"\"outbox\"",
                "dead_lettered_at IS NOT NULL AND last_failure_code = 'materialization-failed'"
            )
        );
        Assert.Equal(
            1L,
            await CountAsync(
                "\"main\".\"billing_inbox\"",
                "dead_lettered_at IS NOT NULL AND last_failure_code = 'materialization-failed'"
            )
        );
    }

    private static IncomingMessage Incoming() =>
        new(
            Guid.NewGuid(),
            "orders",
            "orders.placed",
            1,
            JsonSerializer.SerializeToElement(new { amount = 7 })
        );

    private async Task ReceiveAsync(IncomingMessage message)
    {
        var caller = await OpenAsync();
        await using var transaction = caller.BeginTransaction();
        Assert.Equal(
            InboxReceiveResult.Queued,
            await Inbox.ReceiveAsync(transaction, Subscription, message, Token)
        );
        await transaction.CommitAsync(Token);
    }

    private async Task<SqliteConnection> OpenAsync(int? timeoutSeconds = null)
    {
        var builder = new SqliteConnectionStringBuilder(connection);
        if (timeoutSeconds is { } timeout)
            builder.DefaultTimeout = timeout;
        var session = new SqliteConnection(builder.ConnectionString);
        opened.Add(session);
        await session.OpenAsync(Token);
        return session;
    }

    private static async Task ExecuteAsync(SqliteConnection session, string sql)
    {
        await using var command = session.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    // Only this file's fixed table names and predicates are concatenated.
    private async Task<long> CountAsync(string table, string? where = null)
    {
        await using var command = (await OpenAsync()).CreateCommand();
        command.CommandText =
            "SELECT count(*) FROM " + table + (where is null ? "" : " WHERE " + where);
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }

    private sealed class GatedHandler(bool fails = false) : IInboxHandler<SingleWriterTests>
    {
        private readonly TaskCompletionSource entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task Entered => entered.Task;

        public void Release() => release.TrySetResult();

        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            if (fails)
                throw new InvalidOperationException("The invoice could not be issued.");

            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class CodePolicy(string code) : IInboxFailurePolicy<SingleWriterTests>
    {
        public InboxFailureDecision Decide(InboxFailure failure) =>
            new InboxFailureDecision.DeadLetter(code);
    }

    private sealed class RefusingPublisher : IMessagePublisher
    {
        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No message may reach the publisher.");
    }
}
