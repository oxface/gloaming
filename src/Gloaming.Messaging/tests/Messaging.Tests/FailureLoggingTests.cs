using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// What the dispatcher, the inbox step and their workers log about a failed attempt. The step and the
// worker are the shipped ones over storage steps that fail on demand, so no database is needed.
[Collection(typeof(AttemptsOutsideInstrumentationTests))]
public sealed class FailureLoggingTests
{
    private const string Secret = "secret-4111";

    // An invalid JSON literal, which the parser's message quotes.
    private const string Unreadable = $$"""{"card": t{{Secret}}}""";

    private static readonly Guid MessageId = Guid.NewGuid();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    public async Task UnreadableStoredPayload_WhenItsFailureAccountingFails_IsInNoLogEntry(
        string role
    )
    {
        var storage = new Storage { Payload = Unreadable };

        var (logs, critical) = await AttemptOnceAsync(role, storage);

        AssertNoSecret(logs);
        Assert.True(critical.Names(MessageId));
        Assert.Equal("System.Text.Json.JsonReaderException", critical.Values["FailureType"]);
        Assert.Same(storage.Refused, critical.Exception);
    }

    // Such a row is dead-lettered at once and no failure policy hears of it, so the entry is the
    // only report. A dispatcher that lost its claim meanwhile changed nothing.
    [Theory]
    [InlineData("outbox", true)]
    [InlineData("outbox", false)]
    [InlineData("inbox", true)]
    public async Task UnreadableStoredPayload_WhoseFailureIsAccounted_IsLoggedByTypeWithTheRowsOutcome(
        string role,
        bool recorded
    )
    {
        var storage = new Storage { Payload = Unreadable, Recorded = recorded };
        using var logs = new RecordingLogs();

        if (role == "outbox")
            Assert.Equal(
                recorded ? OutboxDispatchResult.FailureRecorded : OutboxDispatchResult.ClaimLost,
                await new Dispatcher(storage, new Logger<Dispatcher>(logs)).DispatchNextAsync(
                    new Connection(),
                    Token
                )
            );
        else
            Assert.Equal(
                InboxProcessingResult.FailureRecorded,
                await new Processor(storage, new Logger<Processor>(logs)).ProcessNextAsync(
                    new Transaction(),
                    "orders",
                    storage,
                    Token
                )
            );

        var entry = Assert.Single(logs.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.True(entry.Names(MessageId));
        Assert.Equal(role == "outbox" ? "dispatch" : "process", entry.Values["Operation"]);
        Assert.Equal("System.Text.Json.JsonReaderException", entry.Values["FailureType"]);
        Assert.Equal(recorded, entry.Values["DeadLettered"]);
        Assert.Null(entry.Exception);
        AssertNoSecret([entry]);
    }

    [Theory]
    [InlineData("outbox", "publication")]
    [InlineData("outbox", "completion")]
    [InlineData("outbox", "unreadable")]
    [InlineData("inbox", "handling")]
    [InlineData("inbox", "unreadable")]
    public async Task UnconfirmedOutcome_UnderAHostedWorker_IsLoggedOnce(
        string role,
        string failing
    )
    {
        var storage = new Storage
        {
            Payload = failing == "unreadable" ? Unreadable : "{}",
            ConsumerFailure = failing is "publication" or "handling" ? new IOException() : null,
        };

        var (logs, critical) = await AttemptOnceAsync(role, storage);

        Assert.Same(critical, Assert.Single(logs, entry => entry.Level >= LogLevel.Warning));
    }

    // Only the library's own reading of a stored envelope is withheld, whatever the type of the
    // consumer's failure.
    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    public async Task ConsumerJsonException_WhenItsFailureAccountingFails_IsLoggedWithTheException(
        string role
    )
    {
        var failure = new JsonException("the consumer's own parsing");

        var (_, critical) = await AttemptOnceAsync(role, new() { ConsumerFailure = failure });

        Assert.Same(failure, critical.Exception?.InnerException);
    }

    // A consumer's own dispatcher or processor reports with the same property. The worker reads
    // nothing else of the failure: neither its type nor anything it carries.
    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    public async Task AccountingException_SayingTheRetainedEnvelopeIsUnreadable_IsLoggedWithoutItsInnerFailure(
        string role
    )
    {
        var failure = new IOException(Secret);
        var accounting = new TimeoutException("accounting refused");
        Exception reported =
            role == "outbox"
                ? new OutboxFailureAccountingException(MessageId, failure, accounting, true)
                : new InboxFailureAccountingException(
                    "orders",
                    "billing",
                    MessageId,
                    failure,
                    accounting,
                    true
                );

        var (logs, critical) = await AttemptOnceAsync(role, new() { Reported = reported });

        AssertNoSecret(logs);
        Assert.Equal("System.IO.IOException", critical.Values["FailureType"]);
        Assert.Same(accounting, critical.Exception);
    }

    // A disposal that throws replaces the step's exception, so the worker logs that one first.
    [Theory]
    [InlineData("handling")]
    [InlineData("unreadable")]
    public async Task StepFailure_WhenDisposingItsTransactionAlsoThrows_IsLoggedBeforeTheDisposalError(
        string failing
    )
    {
        var storage = new Storage
        {
            Payload = failing == "unreadable" ? Unreadable : "{}",
            ConsumerFailure = failing == "handling" ? new IOException() : null,
            DisposalFailure = new InvalidOperationException("disposal failed"),
        };

        var (logs, critical) = await AttemptOnceAsync("inbox", storage);

        LogEntry[] alerts = [.. logs.Where(entry => entry.Level >= LogLevel.Warning)];
        Assert.Equal([LogLevel.Critical, LogLevel.Error], alerts.Select(entry => entry.Level));
        Assert.True(critical.Names(MessageId));
        Assert.Same(storage.DisposalFailure, alerts[1].Exception);
        AssertNoSecret(logs);
    }

    [Fact]
    public async Task ProcessingStep_CancelledByShutdown_IsNotLogged()
    {
        var storage = new Storage { HandlerWaits = true };
        using var logs = new RecordingLogs();
        await using var provider = Services("inbox", storage, logs);
        var worker = provider.GetRequiredService<IHostedService>();
        await worker.StartAsync(Token);

        await storage.Handling.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await worker.StopAsync(Token);

        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    private static void AssertNoSecret(LogEntry[] logs) => Assert.All(logs, entry =>
        {
            string logged = string.Join(
                '\n',
                [
                    entry.Message,
                    .. entry.Values.Values.Select(value => value?.ToString()),
                    entry.Exception?.ToString(),
                ]
            );
            Assert.DoesNotContain(Secret, logged, StringComparison.Ordinal);
        });

    // Runs the worker until it reports, then stops it, which waits for the attempt to end.
    private static async Task<(LogEntry[] Logs, LogEntry Critical)> AttemptOnceAsync(
        string role,
        Storage storage
    )
    {
        using var logs = new RecordingLogs();
        await using var provider = Services(role, storage, logs);
        var worker = provider.GetRequiredService<IHostedService>();
        await worker.StartAsync(Token);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (logs.Alerts().Length == 0)
                await Task.Delay(10, timeout.Token);
        }
        finally
        {
            await worker.StopAsync(Token);
        }

        return ([.. logs.Entries], Assert.Single(logs.Critical()));
    }

    private static ServiceProvider Services(string role, Storage storage, RecordingLogs logs)
    {
        var services = new ServiceCollection();
        logs.Install(services);
        services.AddSingleton(storage);
        var polling = new WorkerPollingOptions { FailureDelay = TimeSpan.FromHours(1) };
        if (role == "outbox")
        {
            services.AddScoped<IOutboxDispatcher<Store>, Dispatcher>();
            services.AddScoped<IOutboxConnectionSource<Store>, Source>();
            services.AddOutboxWorker<Store>(polling);
        }
        else
        {
            services.AddScoped<IInboxProcessor<Store>, Processor>();
            services.AddKeyedSingleton<IInboxHandler<Store>>("orders", storage);
            services.AddScoped<IInboxTransactionSource<Store>, Source>();
            services.AddInboxWorker<Store>("orders", polling);
        }

        if (storage.Reported is { } reported)
        {
            var throwing = new Throwing(reported);
            services.AddSingleton<IOutboxDispatcher<Store>>(throwing);
            services.AddSingleton<IInboxProcessor<Store>>(throwing);
        }

        return services.BuildServiceProvider();
    }

    private sealed class Store;

    // One retained message and what happens to it.
    private sealed class Storage : IMessagePublisher, IInboxHandler<Store>
    {
        private readonly TaskCompletionSource _handling = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public string Payload { get; init; } = "{}";

        // What the publisher or the handler throws; without it they succeed and, on the outbox,
        // completion is refused.
        public Exception? ConsumerFailure { get; init; }

        // Whether recording a failure changes the row; without it the recording is refused.
        public bool? Recorded { get; init; }

        public IOException Refused { get; } = new("accounting refused");

        public Exception? DisposalFailure { get; init; }

        // What a dispatcher or processor that is not Gloaming's throws.
        public Exception? Reported { get; init; }

        // The handler waits for the worker to stop.
        public bool HandlerWaits { get; init; }

        public Task Handling => _handling.Task;

        public Task<bool> RecordFailureAsync() =>
            Recorded is { } recorded
                ? Task.FromResult(recorded)
                : Task.FromException<bool>(Refused);

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
            ConsumerFailure is null ? Task.CompletedTask : Task.FromException(ConsumerFailure);

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            _handling.TrySetResult();
            if (HandlerWaits)
                return Task.Delay(Timeout.Infinite, cancellationToken);

            return ConsumerFailure is null
                ? Task.CompletedTask
                : Task.FromException(ConsumerFailure);
        }
    }

    private sealed class Throwing(Exception failure)
        : IOutboxDispatcher<Store>,
            IInboxProcessor<Store>
    {
        public Task<OutboxDispatchResult> DispatchNextAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => Task.FromException<OutboxDispatchResult>(failure);

        public Task<InboxProcessingResult> ProcessNextAsync(
            DbTransaction transaction,
            string subscriptionKey,
            IInboxHandler<Store> handler,
            CancellationToken cancellationToken
        ) => Task.FromException<InboxProcessingResult>(failure);
    }

    private sealed class Dispatcher(Storage storage, ILogger<Dispatcher> logger)
        : OutboxDispatcher<Store>(
            storage,
            new() { LeaseDuration = TimeSpan.FromMinutes(1), RetryDelay = TimeSpan.Zero },
            failurePolicy: null,
            logger,
            timeProvider: null
        )
    {
        protected override ValueTask<DbTransaction> BeginTransactionAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult<DbTransaction>(new Transaction());

        protected override Task<RetainedOutgoing?> ClaimAsync(
            DbTransaction transaction,
            Guid leaseToken,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult<RetainedOutgoing?>(
                new(
                    MessageId,
                    "orders",
                    "OrderPlaced",
                    1,
                    storage.Payload,
                    null,
                    null,
                    null,
                    null,
                    null,
                    0,
                    0
                )
            );

        protected override Task<bool> CompleteAsync(
            DbTransaction transaction,
            Guid messageId,
            Guid leaseToken
        ) => Task.FromException<bool>(storage.Refused);

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            Guid messageId,
            Guid leaseToken,
            AccountedFailure failure
        ) => storage.RecordFailureAsync();
    }

    private sealed class Processor(Storage storage, ILogger<Processor> logger)
        : InboxProcessor<Store>(TimeSpan.Zero, failurePolicy: null, logger)
    {
        protected override void RequireLocking(DbTransaction transaction) { }

        protected override Task<RetainedIncoming?> LockNextAsync(
            DbTransaction transaction,
            string subscriptionKey,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult<RetainedIncoming?>(
                new(
                    "billing",
                    MessageId,
                    0,
                    0,
                    "OrderPlaced",
                    1,
                    storage.Payload,
                    null,
                    null,
                    null,
                    null,
                    null
                )
            );

        protected override Task<bool> CompleteAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery
        ) => Task.FromResult(true);

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery,
            AccountedFailure failure
        ) => storage.RecordFailureAsync();
    }

    private sealed class Source(Storage storage)
        : IOutboxConnectionSource<Store>,
            IInboxTransactionSource<Store>
    {
        public Task<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
            Task.FromResult<DbConnection>(new Connection());

        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IInboxTransaction>(new InboxTransaction(storage.DisposalFailure));
    }

    private sealed class InboxTransaction(Exception? disposalFailure) : IInboxTransaction
    {
        public DbTransaction Transaction { get; } = new Transaction();

        public Task CommitAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() =>
            disposalFailure is null
                ? ValueTask.CompletedTask
                : ValueTask.FromException(disposalFailure);
    }

    private sealed class Transaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection { get; } = new Connection();

        public override void Commit() { }

        public override void Rollback() { }

        public override void Save(string savepointName) { }

        public override void Rollback(string savepointName) { }

        public override void Release(string savepointName) { }
    }

    // Passed around, never used.
    private sealed class Connection : DbConnection
    {
        [AllowNull]
        public override string ConnectionString
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override string Database => throw new NotSupportedException();

        public override string DataSource => throw new NotSupportedException();

        public override string ServerVersion => throw new NotSupportedException();

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) =>
            throw new NotSupportedException();

        public override void Close() => throw new NotSupportedException();

        public override void Open() => throw new NotSupportedException();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
}
