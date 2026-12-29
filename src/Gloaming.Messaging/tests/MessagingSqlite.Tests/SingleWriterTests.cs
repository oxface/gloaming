using System.Text.Json;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// What one database writer means for the stores: SQLite's counterpart of the shared suite's
// OutboxCompetitionBehaviour and InboxCompetitionBehaviour. Each proof uses its own database file.
public sealed class SingleWriterTests : IAsyncLifetime
{
    private const string Subscription = "billing";

    private static readonly SqliteInbox<SingleWriterTests> Inbox = new(SqliteBilling.Inbox);
    private static readonly SqliteOutbox<SingleWriterTests> Outbox = new(SqliteBilling.Outbox);

    private readonly string _connection = SqliteBilling.NewDatabase();
    private readonly List<SqliteConnection> _opened = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var setup = await OpenAsync();
        await ExecuteAsync(setup, SqliteBilling.Ddl);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var each in _opened)
            await each.DisposeAsync();
        SqliteBilling.DeleteDatabase(_connection);
    }

    // The step's first statement takes the write lock, even in a deferred transaction, so the
    // delivery stays exclusive while the handler runs and every other writer waits. Without it the
    // competing write commits and the step's later write must upgrade a stale read.
    [Fact]
    public async Task ProcessingStep_WhileItsHandlerRuns_BlocksAnotherWriter()
    {
        await ReceiveAsync(Incoming());
        var caller = await OpenAsync();
        var handler = new GatedHandler();
        await using var transaction = caller.BeginTransaction(deferred: true);
        var step = new SqliteInboxProcessor<SingleWriterTests>(
            SqliteBilling.Inbox,
            TimeSpan.Zero
        ).ProcessAsync(transaction, Subscription, handler, batchSize: 1, Token);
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

        Assert.Equal(new InboxProcessingResult(1, 0), await step);
        await transaction.CommitAsync(Token);
        await ExecuteAsync(await OpenAsync(), "INSERT INTO \"invoices\" (id) VALUES ('after')");
    }

    // The dispatcher commits its claim before it publishes, so it holds no transaction while the
    // publisher runs, and a publisher that waits gives other writers a turn. Were the claim and the
    // completion one transaction, the competing write would fail.
    [Fact]
    public async Task OutboxDispatch_WhileItsPublisherRuns_LetsAnotherWriterCommit()
    {
        await EnqueueAsync(Outgoing());
        var publisher = new BlockedPublisher();
        var dispatch = new SqliteOutboxDispatcher<SingleWriterTests>(
            SqliteBilling.Outbox,
            publisher,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        ).DispatchAsync(await OpenAsync(), 1, Token);
        try
        {
            await publisher.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);

            var competitor = await OpenAsync(timeoutSeconds: 1);
            await ExecuteAsync(competitor, "INSERT INTO \"invoices\" (id) VALUES ('competitor')");
        }
        finally
        {
            publisher.Release();
        }

        Assert.Equal(new OutboxDispatchResult(1, 0, 0), await dispatch);
    }

    // SQLite cannot upgrade a deferred transaction's read to a write once another connection has
    // committed since the read: the enqueue fails closed with SQLITE_BUSY_SNAPSHOT and writes
    // nothing. Without the concurrent commit the same caller enqueues.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enqueue_AfterAReadInADeferredTransaction_FailsOnlyIfAnotherCommitIntervened(
        bool concurrentCommit
    )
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

        var message = Outgoing();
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

    private static IncomingMessage Incoming() =>
        new(
            Guid.NewGuid(),
            "orders",
            "orders.placed",
            1,
            JsonSerializer.SerializeToElement(new { amount = 7 })
        );

    private static OutgoingMessage Outgoing() =>
        new(
            Guid.NewGuid(),
            "billing.invoiced",
            "billing.invoiced",
            1,
            JsonSerializer.SerializeToElement(new { amount = 7 })
        );

    private async Task EnqueueAsync(OutgoingMessage message)
    {
        var caller = await OpenAsync();
        await using var transaction = caller.BeginTransaction();
        await Outbox.EnqueueAsync(transaction, message, Token);
        await transaction.CommitAsync(Token);
    }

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
        var builder = new SqliteConnectionStringBuilder(_connection);
        if (timeoutSeconds is { } timeout)
            builder.DefaultTimeout = timeout;
        var session = new SqliteConnection(builder.ConnectionString);
        _opened.Add(session);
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

    private sealed class GatedHandler : IInboxHandler<SingleWriterTests>
    {
        private readonly TaskCompletionSource _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
        }
    }
}
