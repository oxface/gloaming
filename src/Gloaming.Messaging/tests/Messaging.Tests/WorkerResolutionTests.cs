using System.Data.Common;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// A worker resolves what an attempt calls in the attempt's own scope. Startup has already proven
// the registrations, so a later failure there comes from a consumer's scoped factory or disposal,
// such as a lost connection, and is retried like any other failed attempt.
public sealed class WorkerResolutionTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("outbox", "resolution")]
    [InlineData("outbox", "disposal")]
    [InlineData("inbox", "resolution")]
    [InlineData("inbox", "disposal")]
    [InlineData("due intents", "resolution")]
    [InlineData("due intents", "disposal")]
    [InlineData("recurring intents", "resolution")]
    [InlineData("recurring intents", "disposal")]
    public async Task WorkerAttempt_WhoseScopeFailsAfterStartup_IsLoggedAndRetriedAfterTheFailureDelay(
        string role,
        string failing
    )
    {
        // Startup resolves the first; the first attempt finds work, so the second follows at once.
        var scopes = new FailingScopes(failing, failingScope: 3);
        var clock = new TimerSignallingTimeProvider();
        using var logs = new RecordingLogs();
        await using var provider = Services(role, scopes, clock, logs).BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            provider.GetRequiredService<IHostedService>()
        );
        await worker.StartAsync(Token);
        try
        {
            var delay = clock.TimerStartedAsync([Idle, Failure], Token).WaitAsync(Patience, Token);
            // A worker that faults ends here with the scope's exception.
            await await Task.WhenAny(delay, worker.ExecuteTask!);
            Assert.Equal(Failure, await delay);
            Assert.Equal(3, scopes.Count);
            var entry = Assert.Single(logs.Alerts());
            Assert.Equal(LogLevel.Error, entry.Level);
            Assert.Same(scopes.Unavailable, entry.Exception);

            clock.Advance(Failure);
            await scopes.Recovered.WaitAsync(Patience, Token);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(Patience, Token);
        }

        Assert.False(worker.ExecuteTask!.IsFaulted);
        Assert.Single(logs.Alerts());
    }

    // The disposal's exception must not replace the report that a completion was not confirmed.
    [Fact]
    public async Task WorkerAttempt_WhoseScopeFailsAfterTheAttemptFailed_IsLoggedForBoth()
    {
        var unconfirmed = new OutboxCompletionException(Guid.NewGuid(), new TimeoutException());
        var scopes = new FailingScopes(
            "disposal",
            failingScope: 3,
            new OutboxOutcomeNotConfirmedException(new(0, 0, 0), [unconfirmed], [])
        );
        var clock = new TimerSignallingTimeProvider();
        using var logs = new RecordingLogs();
        await using var provider = Services("outbox", scopes, clock, logs).BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();
        await worker.StartAsync(Token);
        try
        {
            Assert.Equal(
                Failure,
                await clock.TimerStartedAsync([Idle, Failure], Token).WaitAsync(Patience, Token)
            );
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(Patience, Token);
        }

        Assert.Equal(
            [(LogLevel.Critical, unconfirmed), (LogLevel.Error, scopes.Unavailable)],
            logs.Alerts().Select(entry => (entry.Level, entry.Exception!))
        );
    }

    // The logger throws on every entry. It gets the failure and then its own exception, and what it
    // throws at that has no place left to go.
    [Theory]
    [InlineData("outbox", "attempt")]
    [InlineData("outbox", "disposal")]
    [InlineData("inbox", "attempt")]
    [InlineData("inbox", "resolution")]
    [InlineData("due intents", "attempt")]
    [InlineData("due intents", "resolution")]
    [InlineData("recurring intents", "attempt")]
    [InlineData("recurring intents", "resolution")]
    public async Task FailedAttempt_WhoseLoggerThrows_IsRetriedAfterTheFailureDelay(
        string role,
        string failing
    )
    {
        var attemptFailure = failing == "attempt" ? new IOException("attempt") : null;
        var scopes = new FailingScopes(failing, failingScope: 3, attemptFailure);
        var clock = new TimerSignallingTimeProvider();
        // A cancellation that the logger throws is a fault like any other.
        using var logs = new RecordingLogs { Fault = new OperationCanceledException("logger") };
        await using var provider = Services(role, scopes, clock, logs).BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            provider.GetRequiredService<IHostedService>()
        );
        await worker.StartAsync(Token);
        try
        {
            var delay = clock.TimerStartedAsync([Idle, Failure], Token).WaitAsync(Patience, Token);
            // A worker that faults ends here with the logger's exception.
            await await Task.WhenAny(delay, worker.ExecuteTask!);
            Assert.Equal(Failure, await delay);
            Assert.Equal(
                [attemptFailure ?? (Exception)scopes.Unavailable, logs.Fault],
                logs.Alerts().Select(entry => entry.Exception)
            );

            clock.Advance(Failure);
            await scopes.Recovered.WaitAsync(Patience, Token);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(Patience, Token);
        }

        Assert.False(worker.ExecuteTask!.IsFaulted);
    }

    // The clock stands still, so only the stop can end the delay.
    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    [InlineData("due intents")]
    [InlineData("recurring intents")]
    public async Task FailureDelay_AfterALoggerFault_EndsWithTheStop(string role)
    {
        var scopes = new FailingScopes("attempt", failingScope: 3, new IOException("attempt"));
        var clock = new TimerSignallingTimeProvider();
        using var logs = new RecordingLogs { Fault = new InvalidOperationException("logger") };
        await using var provider = Services(role, scopes, clock, logs).BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            provider.GetRequiredService<IHostedService>()
        );
        await worker.StartAsync(Token);
        await Task.WhenAny(
            clock.TimerStartedAsync([Failure], Token).WaitAsync(Patience, Token),
            worker.ExecuteTask!
        );

        await worker.StopAsync(Token).WaitAsync(Patience, Token);

        Assert.True(worker.ExecuteTask!.IsCanceled);
        Assert.Equal(3, scopes.Count);
    }

    // Nothing was published and the claim expires by itself, so this is an ordinary failed attempt.
    [Fact]
    public async Task OutboxWorker_WhoseClaimIsUnconfirmed_LogsAnErrorNamingTheMessageAndRetries()
    {
        var messageId = Guid.NewGuid();

        var entry = await LogUnconfirmedClaimAsync(messageId);

        Assert.True(entry.Names(messageId));
    }

    [Fact]
    public async Task OutboxWorker_WhoseClaimOfSeveralIsUnconfirmed_LogsOneErrorNamingThemAll()
    {
        Guid[] messageIds = [Guid.NewGuid(), Guid.NewGuid()];

        var entry = await LogUnconfirmedClaimAsync(messageIds);

        // Text, because a structured log can write a list as the name of its type.
        Assert.Equal(string.Join(", ", messageIds), entry.Values["MessageIds"]);
    }

    [Fact]
    public async Task OutboxWorker_WhoseClaimOfMoreThanTenIsUnconfirmed_LogsTheirCountAndTheFirstTen()
    {
        Guid[] messageIds = [.. Enumerable.Range(0, 25).Select(_ => Guid.NewGuid())];

        var entry = await LogUnconfirmedClaimAsync(messageIds);

        Assert.Equal(25, entry.Values["MessageCount"]);
        Assert.Equal(string.Join(", ", messageIds.Take(10)), entry.Values["MessageIds"]);
    }

    // Runs a worker over one unconfirmed claim until it has retried, and returns its one entry.
    private static async Task<LogEntry> LogUnconfirmedClaimAsync(params Guid[] messageIds)
    {
        var unconfirmed = new OutboxClaimNotConfirmedException(messageIds, new TimeoutException());
        var scopes = new FailingScopes("attempt", failingScope: 3, unconfirmed);
        var clock = new TimerSignallingTimeProvider();
        using var logs = new RecordingLogs();
        await using var provider = Services("outbox", scopes, clock, logs).BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();
        await worker.StartAsync(Token);
        try
        {
            Assert.Equal(
                Failure,
                await clock.TimerStartedAsync([Idle, Failure], Token).WaitAsync(Patience, Token)
            );
            clock.Advance(Failure);
            await scopes.Recovered.WaitAsync(Patience, Token);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(Patience, Token);
        }

        var entry = Assert.Single(logs.Alerts());
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Same(unconfirmed, entry.Exception);

        return entry;
    }

    [Fact]
    public void PollingOptions_LeftUnset_WaitAHundredMillisecondsWhenIdleAndOneSecondAfterAFailure()
    {
        var polling = new WorkerPollingOptions();

        Assert.Equal(TimeSpan.FromMilliseconds(100), polling.IdleDelay);
        Assert.Equal(TimeSpan.FromSeconds(1), polling.FailureDelay);
    }

    private static ServiceCollection Services(
        string role,
        FailingScopes scopes,
        TimeProvider clock,
        RecordingLogs logs
    )
    {
        var services = new ServiceCollection();
        logs.Install(services);
        services.AddSingleton(clock);
        services.AddScoped(_ => scopes.Resolve());
        if (role == "outbox")
        {
            services.AddScoped<IOutboxDispatcher<Store>>(scope => scope.GetRequiredService<Work>());
            services.AddScoped<IOutboxConnectionSource<Store>, Source>();
            services.AddOutboxWorker<Store>(new() { IdleDelay = Idle, FailureDelay = Failure });
        }
        else if (role == "due intents")
        {
            services.AddScoped<IDueIntents<Store>>(scope => scope.GetRequiredService<Work>());
            services.AddDueIntentScopes<Store>(["orders"]);
            services.AddScoped<IInboxTransactionSource<Store>, Source>();
            services.AddDueIntentWorker<Store>(new() { IdleDelay = Idle, FailureDelay = Failure });
        }
        else if (role == "recurring intents")
        {
            services.AddScoped<IRecurringIntents<Store>>(scope => scope.GetRequiredService<Work>());
            services.AddRecurringGenerations<Store>([
                new(
                    new("orders", Guid.NewGuid(), Guid.NewGuid()),
                    new IntervalRecurrenceCalendar(
                        "hourly-v1",
                        DateTimeOffset.UnixEpoch,
                        TimeSpan.FromHours(1)
                    ),
                    MissedOccurrences.Skip,
                    new EnvelopeFactory(_ => throw new NotSupportedException())
                ),
            ]);
            services.AddScoped<IInboxTransactionSource<Store>, Source>();
            services.AddRecurringIntentWorker<Store>(
                new() { IdleDelay = Idle, FailureDelay = Failure }
            );
        }
        else
        {
            services.AddScoped<IInboxProcessor<Store>>(scope => scope.GetRequiredService<Work>());
            services.AddKeyedScoped<IInboxHandler<Store>, Handler>("orders");
            services.AddScoped<IInboxTransactionSource<Store>, Source>();
            services.AddInboxWorker<Store>(
                "orders",
                new() { IdleDelay = Idle, FailureDelay = Failure }
            );
        }

        return services;
    }

    private sealed class Store;

    // One consumer scoped service whose factory or disposal fails in one chosen scope.
    private sealed class FailingScopes(
        string failing,
        int failingScope,
        Exception? attemptFailure = null
    )
    {
        private readonly TaskCompletionSource _recovered = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _count;

        internal InvalidOperationException Unavailable { get; } = new("connection lost");

        internal int Count => Volatile.Read(ref _count);

        // Completes when an attempt runs in a scope after the failing one.
        internal Task Recovered => _recovered.Task;

        internal Work Resolve()
        {
            int scope = Interlocked.Increment(ref _count);
            if (scope == failingScope && failing == "resolution")
                throw Unavailable;

            return new(this, scope);
        }

        internal bool Attempt(int scope)
        {
            if (scope == failingScope && attemptFailure is not null)
                throw attemptFailure;

            if (scope <= failingScope)
                return true;

            _recovered.TrySetResult();
            return false;
        }

        internal void Dispose(int scope)
        {
            if (scope == failingScope && failing == "disposal")
                throw Unavailable;
        }
    }

    // Finds work through the failing scope and none after it.
    private sealed class Work(FailingScopes scopes, int scope)
        : IOutboxDispatcher<Store>,
            IInboxProcessor<Store>,
            IDueIntents<Store>,
            IRecurringIntents<Store>,
            IAsyncDisposable
    {
        public Task<OutboxDispatchResult> DispatchAsync(
            DbConnection connection,
            int batchSize,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                scopes.Attempt(scope)
                    ? new OutboxDispatchResult(1, 0, 0)
                    : new OutboxDispatchResult(0, 0, 0)
            );

        public Task<InboxProcessingResult> ProcessAsync(
            DbTransaction transaction,
            string subscriptionKey,
            IInboxHandler<Store> handler,
            int batchSize,
            CancellationToken cancellationToken
        )
        {
            Assert.Equal(1, batchSize);
            return Task.FromResult(
                scopes.Attempt(scope)
                    ? new InboxProcessingResult(1, 0)
                    : new InboxProcessingResult(0, 0)
            );
        }

        public Task<IReadOnlyList<Guid>> ReleaseAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset cutoff,
            int maxCount,
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<Guid>>(scopes.Attempt(scope) ? [Guid.NewGuid()] : []);

        public Task StageAsync(
            DbTransaction transaction,
            DueIntentKey key,
            DateTimeOffset dueAt,
            OutgoingMessage message,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<DueIntentSuppression> SuppressAsync(
            DbTransaction transaction,
            DueIntentKey key,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<DueIntentBatchSuppression> SuppressPendingAsync(
            DbTransaction transaction,
            string scopeKey,
            Guid scheduleId,
            int maxCount,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<RecurrencePlan> PlanAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            IRecurrenceCalendar calendar,
            MissedOccurrences missed,
            DateTimeOffset observedAt,
            int maxExamined,
            IRecurrenceEnvelopeFactory envelopeFactory,
            CancellationToken cancellationToken
        ) => Task.FromResult(new RecurrencePlan(0, 0, MoreWork: scopes.Attempt(scope)));

        public Task RegisterAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            IRecurrenceCalendar calendar,
            MissedOccurrences missed,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<RecurrenceStop> StopAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            int maxCount,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            scopes.Dispose(scope);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Source : IOutboxConnectionSource<Store>, IInboxTransactionSource<Store>
    {
        public Task<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
            Task.FromResult<DbConnection>(null!);

        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IInboxTransaction>(new NoTransaction());
    }

    private sealed class NoTransaction : IInboxTransaction
    {
        public DbTransaction Transaction => null!;

        public Task CommitAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Handler : IInboxHandler<Store>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
