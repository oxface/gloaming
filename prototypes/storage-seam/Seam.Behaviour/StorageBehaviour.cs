using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Gloaming.Messaging;
using Microsoft.EntityFrameworkCore;
using Seam.Contracts;
using Seam.EntityFrameworkCore;
using Xunit;

namespace Seam.Behaviour;

/// <summary>
/// The one behaviour suite. A database suite derives once and supplies its harness; xUnit runs these
/// inherited facts in the deriving assembly.
/// </summary>
public abstract class StorageBehaviour(StorageHarness harness) : IAsyncLifetime
{
    protected StorageHarness H { get; } = harness;

    public async ValueTask InitializeAsync() => await H.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    protected void Report(string line)
    {
        string? path = Environment.GetEnvironmentVariable("SEAM_REPORT");
        if (path is not null)
            File.AppendAllText(path, $"[{H.Name}] {line}{Environment.NewLine}");
    }

    protected static OutgoingMessage Message(string route = "orders.placed", Guid? id = null) =>
        new(
            id ?? Guid.CreateVersion7(),
            route,
            "OrderPlaced",
            1,
            JsonSerializer.SerializeToElement(new { order = 1 })
        );

    protected async Task<long> CountAsync(string sql)
    {
        await using var connection = await H.OpenAsync();
        return Convert.ToInt64(await connection.ExecuteScalarAsync(sql));
    }

    private async Task InsertOrderAsync(DbConnection connection, DbTransaction transaction, string note) =>
        await connection.ExecuteAsync(
            $"INSERT INTO {H.OrdersTable} (id, note, at) VALUES (@Id, @Note, @At)",
            new { Id = Guid.NewGuid(), Note = note, At = DateTimeOffset.UtcNow },
            transaction
        );

    [Fact]
    public async Task DapperProducerCommitsBusinessRowAndMessageTogether()
    {
        var outbox = H.Outbox<DapperModule>();
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await InsertOrderAsync(connection, transaction, "committed");
            await outbox.EnqueueAsync(transaction, Message());
            await transaction.CommitAsync();
        }

        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await InsertOrderAsync(connection, transaction, "rolled back");
            await outbox.EnqueueAsync(transaction, Message());
            await transaction.RollbackAsync();
        }

        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM {H.OrdersTable}"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM {H.OutboxTable}"));
        Report("Dapper producer: commit kept 1 order + 1 message; rollback kept neither.");
    }

    [Fact]
    public async Task EfProducerEnqueuesInTheContextTransaction()
    {
        var outbox = H.Outbox<ShopContext>();
        await using (var connection = await H.OpenAsync())
        await using (var database = H.Context(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync();
            database.Orders.Add(new() { Id = Guid.NewGuid(), Note = "ef", At = DateTimeOffset.UtcNow });
            await database.SaveChangesAsync();
            await outbox.EnqueueAsync(database.NativeTransaction(), Message());
            await transaction.CommitAsync();
        }

        await using (var connection = await H.OpenAsync())
        await using (var database = H.Context(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync();
            await outbox.EnqueueAsync(database.NativeTransaction(), Message());
            database.Orders.Add(new() { Id = Guid.NewGuid(), Note = "ef-rollback", At = DateTimeOffset.UtcNow });
            await database.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM {H.OrdersTable}"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM {H.OutboxTable}"));
        Report("EF producer: enqueue on GetDbTransaction() commits/rolls back with SaveChanges (either order).");
    }

    [Fact]
    public async Task EnqueueOnAnEndedTransactionIsRefusedByTheDriver()
    {
        await using var connection = await H.OpenAsync();
        var transaction = await H.BeginCallerTransactionAsync(connection);
        await transaction.CommitAsync();
        var failure = await Record.ExceptionAsync(() => H.Outbox<DapperModule>().EnqueueAsync(transaction, Message()));
        Assert.NotNull(failure);
        Assert.Equal(0, await CountAsync($"SELECT COUNT(*) FROM {H.OutboxTable}"));
        Report($"Enqueue after commit: driver refused with {failure!.GetType().Name}: {failure.Message}");
    }

    [Fact]
    public async Task DuplicateMessageIdIsClassifiedByThePackageClassifier()
    {
        var id = Guid.CreateVersion7();
        await using var connection = await H.OpenAsync();
        await using var transaction = await H.BeginCallerTransactionAsync(connection);
        await H.Outbox<DapperModule>().EnqueueAsync(transaction, Message(id: id));
        var failure = await Assert.ThrowsAnyAsync<DbException>(() =>
            H.Outbox<DapperModule>().EnqueueAsync(transaction, Message(id: id))
        );
        Assert.True(H.IsUniqueViolation(failure));
        Report($"Duplicate key: {H.DescribeError(failure)}; DbException.SqlState={failure.SqlState ?? "null"}");
    }

    [Fact]
    public async Task ConcurrentWorkersPublishEachMessageOnce()
    {
        const int messages = 200;
        const int workers = 4;
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            for (int i = 0; i < messages; i++)
                await H.Outbox<DapperModule>().EnqueueAsync(transaction, Message());
            await transaction.CommitAsync();
        }

        var publisher = new RecordingPublisher();
        var dispatcher = H.Dispatcher<DapperModule>(
            publisher,
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
        );
        var perWorker = new int[workers];
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(
            Enumerable
                .Range(0, workers)
                .Select(worker =>
                    Task.Run(async () =>
                    {
                        await using var connection = await H.OpenAsync();
                        while (await dispatcher.DispatchNextAsync(connection) == OutboxDispatchResult.Published)
                            perWorker[worker]++;
                    })
                )
        );
        clock.Stop();

        Assert.Equal(messages, publisher.Published.Count);
        Assert.Equal(messages, publisher.Published.Distinct().Count());
        Assert.Equal(
            messages,
            await CountAsync($"SELECT COUNT(*) FROM {H.OutboxTable} WHERE dispatched_at IS NOT NULL")
        );
        Report(
            $"{workers} workers, {messages} messages: each published once in {clock.ElapsedMilliseconds} ms; per worker [{string.Join(", ", perWorker)}]"
        );
    }

    [Fact]
    public async Task FailureAccountingRetriesThenDeadLetters()
    {
        var poison = Message(route: "poison");
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await H.Outbox<DapperModule>().EnqueueAsync(transaction, poison);
            await H.Outbox<DapperModule>().EnqueueAsync(transaction, Message());
            await transaction.CommitAsync();
        }

        var dispatcher = H.Dispatcher<DapperModule>(
            new RecordingPublisher(fail: "poison"),
            new(TimeSpan.FromSeconds(30), TimeSpan.Zero),
            new PoisonPolicy()
        );
        var results = new List<OutboxDispatchResult>();
        await using (var connection = await H.OpenAsync())
        {
            OutboxDispatchResult result;
            while ((result = await dispatcher.DispatchNextAsync(connection)) != OutboxDispatchResult.NoWork)
                results.Add(result);
        }

        Assert.Equal(3, results.Count(r => r == OutboxDispatchResult.FailureRecorded));
        Assert.Equal(1, results.Count(r => r == OutboxDispatchResult.Published));
        Assert.Equal(
            1,
            await CountAsync(
                $"SELECT COUNT(*) FROM {H.OutboxTable} WHERE failure_count = 3 AND dead_lettered_at IS NOT NULL AND last_failure_code = 'poison' AND lease_token IS NULL"
            )
        );
        Report($"Failure accounting: [{string.Join(", ", results)}]; poison row dead-lettered after 3 recorded failures.");
    }

    [Fact]
    public async Task ExpiredLeaseIsReclaimedAndTheLateCompletionIsFenced()
    {
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await H.Outbox<DapperModule>().EnqueueAsync(transaction, Message());
            await transaction.CommitAsync();
        }

        var publisher = new GatedPublisher();
        var dispatcher = H.Dispatcher<DapperModule>(
            publisher,
            new(TimeSpan.FromMilliseconds(400), TimeSpan.Zero)
        );
        var slow = Task.Run(async () =>
        {
            await using var connection = await H.OpenAsync();
            return await dispatcher.DispatchNextAsync(connection);
        });
        await publisher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromMilliseconds(800));
        OutboxDispatchResult second;
        await using (var connection = await H.OpenAsync())
            second = await dispatcher.DispatchNextAsync(connection);
        publisher.Release.SetResult();
        var first = await slow.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(OutboxDispatchResult.Published, second);
        Assert.Equal(OutboxDispatchResult.ClaimLost, first);
        Assert.Equal(2, publisher.Calls);
        Assert.Equal(
            1,
            await CountAsync(
                $"SELECT COUNT(*) FROM {H.OutboxTable} WHERE dispatched_at IS NOT NULL AND attempts = 2 AND revision = 3"
            )
        );
        Report($"Lease fence: reclaim after expiry -> {second}; late completion -> {first}; publisher called {publisher.Calls}x.");
    }

    [Fact]
    public async Task DispatcherRunsOnTheEfContextConnection()
    {
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await H.Outbox<ShopContext>().EnqueueAsync(transaction, Message());
            await transaction.CommitAsync();
        }

        await using var efConnection = await H.OpenAsync();
        await using var database = H.Context(efConnection);
        var result = await H.Dispatcher<ShopContext>(
                new RecordingPublisher(),
                new(TimeSpan.FromSeconds(30), TimeSpan.Zero)
            )
            .DispatchNextAsync(database.NativeConnection());
        Assert.Equal(OutboxDispatchResult.Published, result);
        Report("Dispatcher on the EF context's GetDbConnection(): Published.");
    }

    [Fact]
    public async Task InboxDapperHandlerCommitsEffectsWithCompletionOrAccountsFailure()
    {
        var inbox = H.Inbox<DapperModule>();
        var first = Incoming("fail");
        var second = Incoming("ok");
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            Assert.Equal(InboxReceiveResult.Queued, await inbox.ReceiveAsync(transaction, "sub", first));
            Assert.Equal(InboxReceiveResult.AlreadyReceived, await inbox.ReceiveAsync(transaction, "sub", first));
            await transaction.CommitAsync();
        }

        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await inbox.ReceiveAsync(transaction, "sub", second);
            await transaction.CommitAsync();
        }

        var processor = H.Processor<DapperModule>(TimeSpan.FromMinutes(5));
        var handler = new DapperOrderHandler(H.OrdersTable);
        var results = new List<InboxProcessingResult>();
        for (int i = 0; i < 3; i++)
        {
            await using var connection = await H.OpenAsync();
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            results.Add(await processor.ProcessNextAsync(transaction, "sub", handler));
            await transaction.CommitAsync();
        }

        Assert.Equal(
            [InboxProcessingResult.FailureRecorded, InboxProcessingResult.Processed, InboxProcessingResult.NoWork],
            results
        );
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM {H.OrdersTable}"));
        Assert.Equal(
            1,
            await CountAsync($"SELECT COUNT(*) FROM {H.InboxTable} WHERE failure_count = 1 AND processed_at IS NULL")
        );
        Report($"Inbox (Dapper handler, caller commits): [{string.Join(", ", results)}]; failed handler's write rolled back to the savepoint.");
    }

    [Fact]
    public async Task InboxEfHandlerSavesInTheProcessorTransaction()
    {
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await H.Inbox<ShopContext>().ReceiveAsync(transaction, "sub", Incoming("ok"));
            await transaction.CommitAsync();
        }

        InboxProcessingResult result;
        await using (var connection = await H.OpenAsync())
        await using (var database = H.Context(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync();
            result = await H.Processor<ShopContext>(TimeSpan.FromMinutes(5))
                .ProcessNextAsync(database.NativeTransaction(), "sub", new EfOrderHandler(database));
            await transaction.CommitAsync();
        }

        Assert.Equal(InboxProcessingResult.Processed, result);
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM {H.OrdersTable}"));
        Assert.Equal(1, await CountAsync($"SELECT COUNT(*) FROM {H.InboxTable} WHERE processed_at IS NOT NULL"));
        Report("Inbox (EF handler): transaction begun through EF, SaveChanges inside it, no UseTransaction adoption.");
    }

    [Fact]
    public async Task ReceiptsSerializeConcurrentAttempts()
    {
        const int attempts = 8;
        var key = new ReceiptKey("tenant-1", "place-order", Guid.NewGuid());
        int executions = 0;
        var results = new ConcurrentBag<string>();
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(
            Enumerable
                .Range(0, attempts)
                .Select(_ =>
                    Task.Run(async () =>
                    {
                        await using var connection = await H.OpenAsync();
                        await using var transaction = await H.BeginCallerTransactionAsync(connection);
                        var attempt = await H.AcquireAsync(transaction, key, "input");
                        if (attempt.Result is null)
                        {
                            Interlocked.Increment(ref executions);
                            await Task.Delay(50);
                            await H.RetainAsync(transaction, key, "input", "order-42");
                            results.Add("order-42");
                        }
                        else
                            results.Add(attempt.Result);
                        await transaction.CommitAsync();
                    })
                )
        );

        Assert.Equal(1, executions);
        Assert.All(results, r => Assert.Equal("order-42", r));
        Report($"Receipts: {attempts} concurrent attempts (caller transactions as the test opens them) -> {executions} execution, {clock.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task CommandTimeoutComesFromTheConnectionString()
    {
        await using var connection = await H.OpenAsync(commandTimeoutSeconds: 7);
        await using var command = connection.CreateCommand();
        Assert.Equal(7, command.CommandTimeout);
        Report("CreateCommand().CommandTimeout follows the connection string (7 s).");
    }

    [Fact]
    public async Task HandlerTransactionAndOtherWriters()
    {
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await H.Inbox<DapperModule>().ReceiveAsync(transaction, "sub", Incoming("ok"));
            await transaction.CommitAsync();
        }

        var handler = new SlowHandler(TimeSpan.FromMilliseconds(1500));
        var processing = Task.Run(async () =>
        {
            await using var connection = await H.OpenAsync();
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            var result = await H.Processor<DapperModule>(TimeSpan.FromMinutes(5))
                .ProcessNextAsync(transaction, "sub", handler);
            await transaction.CommitAsync();
            return result;
        });
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var waited = Stopwatch.StartNew();
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await H.Outbox<DapperModule>().EnqueueAsync(transaction, Message());
            await transaction.CommitAsync();
        }
        waited.Stop();
        Assert.Equal(InboxProcessingResult.Processed, await processing);

        string shortTimeout;
        var handler2 = new SlowHandler(TimeSpan.FromMilliseconds(2500));
        await using (var connection = await H.OpenAsync())
        {
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await H.Inbox<DapperModule>().ReceiveAsync(transaction, "sub", Incoming("ok2"));
            await transaction.CommitAsync();
        }
        var processing2 = Task.Run(async () =>
        {
            await using var connection = await H.OpenAsync();
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            var result = await H.Processor<DapperModule>(TimeSpan.FromMinutes(5))
                .ProcessNextAsync(transaction, "sub", handler2);
            await transaction.CommitAsync();
            return result;
        });
        await handler2.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var timed = Stopwatch.StartNew();
        try
        {
            await using var connection = await H.OpenAsync(commandTimeoutSeconds: 1);
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await H.Outbox<DapperModule>().EnqueueAsync(transaction, Message());
            await transaction.CommitAsync();
            shortTimeout = $"succeeded in {timed.ElapsedMilliseconds} ms";
        }
        catch (DbException failure)
        {
            shortTimeout = $"failed after {timed.ElapsedMilliseconds} ms: {H.DescribeError(failure)}";
        }
        Assert.Equal(InboxProcessingResult.Processed, await processing2);

        if (H.SingleWriter)
            Assert.True(waited.ElapsedMilliseconds > 1000);
        else
            Assert.True(waited.ElapsedMilliseconds < 1000);
        Report(
            $"Producer enqueue while a 1500 ms inbox handler runs: waited {waited.ElapsedMilliseconds} ms. With a 1 s timeout against a 2500 ms handler: {shortTimeout}."
        );
    }

    [Fact]
    public async Task DefaultBeginTransactionAndTheWriteLock()
    {
        await using var holder = await H.OpenAsync();
        await using var held = await holder.BeginTransactionAsync();
        string outcome;
        var clock = Stopwatch.StartNew();
        try
        {
            await using var connection = await H.OpenAsync(commandTimeoutSeconds: 1);
            await using var transaction = await H.BeginCallerTransactionAsync(connection);
            await H.Outbox<DapperModule>().EnqueueAsync(transaction, Message());
            await transaction.CommitAsync();
            outcome = $"another writer committed in {clock.ElapsedMilliseconds} ms";
        }
        catch (DbException failure)
        {
            outcome = $"another writer failed after {clock.ElapsedMilliseconds} ms: {H.DescribeError(failure)}";
        }

        var isolation = held.IsolationLevel;
        await held.RollbackAsync();
        Report($"Open base BeginTransactionAsync() with no statement (IsolationLevel={isolation}): {outcome}.");
    }

    [Fact]
    public async Task EfOrdersByDateTimeOffset()
    {
        await using var connection = await H.OpenAsync();
        await using var database = H.Context(connection);
        database.Orders.Add(new() { Id = Guid.NewGuid(), Note = "a", At = DateTimeOffset.UtcNow });
        await database.SaveChangesAsync();
        var failure = await Record.ExceptionAsync(() => database.Orders.OrderBy(o => o.At).ToListAsync());
        Report(
            failure is null
                ? "EF LINQ OrderBy(DateTimeOffset): translated."
                : $"EF LINQ OrderBy(DateTimeOffset): {failure.GetType().Name}: {failure.Message.Split('\n')[0]}"
        );
    }

    protected static IncomingMessage Incoming(string name) =>
        new(Guid.CreateVersion7(), "producer", name, 1, JsonSerializer.SerializeToElement(new { order = 1 }));

    private sealed class RecordingPublisher(string? fail = null) : IMessagePublisher
    {
        public ConcurrentBag<Guid> Published { get; } = [];

        public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (message.RouteKey == fail)
                throw new InvalidOperationException("transport refused");
            Published.Add(message.MessageId);
        }
    }

    private sealed class GatedPublisher : IMessagePublisher
    {
        private int _calls;
        public int Calls => _calls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                Entered.SetResult();
                await Release.Task;
            }
        }
    }

    private sealed class PoisonPolicy : IOutboxFailurePolicy<DapperModule>
    {
        public OutboxFailureDecision Decide(OutboxFailure failure) =>
            failure.FailureCount >= 3
                ? new OutboxFailureDecision.DeadLetter("poison")
                : new OutboxFailureDecision.RetryAfter(TimeSpan.Zero, "retry");
    }

    private sealed class DapperOrderHandler(string orders) : IInboxHandler<DapperModule>
    {
        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            var connection = delivery.Transaction.Connection!;
            await connection.ExecuteAsync(
                $"INSERT INTO {orders} (id, note, at) VALUES (@Id, @Note, @At)",
                new { Id = Guid.NewGuid(), Note = delivery.Message.MessageName, At = DateTimeOffset.UtcNow },
                delivery.Transaction
            );
            if (delivery.Message.MessageName == "fail")
                throw new InvalidOperationException("business refusal after a write");
        }
    }

    private sealed class EfOrderHandler(ShopContext database) : EfInboxHandler<ShopContext>(database)
    {
        protected override Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
        {
            Database.Orders.Add(new() { Id = Guid.NewGuid(), Note = message.MessageName, At = DateTimeOffset.UtcNow });
            return Task.CompletedTask;
        }
    }

    private sealed class SlowHandler(TimeSpan duration) : IInboxHandler<DapperModule>
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Task.Delay(duration, CancellationToken.None);
        }
    }
}
