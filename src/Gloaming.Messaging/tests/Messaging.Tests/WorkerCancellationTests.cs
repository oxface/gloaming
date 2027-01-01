using System.Data.Common;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// A worker that is stopped during an attempt ends without a fault or a logged failure. The attempt's
// cancellation can carry the worker's token, or another one or none: a driver, a consumer's connection
// source or a linked deadline can have thrown it.
public sealed class WorkerCancellationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("outbox", true)]
    [InlineData("outbox", false)]
    [InlineData("inbox", true)]
    [InlineData("inbox", false)]
    [InlineData("due intents", true)]
    [InlineData("due intents", false)]
    [InlineData("recurring intents", true)]
    [InlineData("recurring intents", false)]
    [InlineData("retention", true)]
    [InlineData("retention", false)]
    public async Task Worker_StoppedDuringAnAttempt_EndsWithoutALoggedFailure(
        string role,
        bool withItsToken
    )
    {
        var (alerts, execution) = await StopDuringAsync(
            role,
            new(
                stopping =>
                    withItsToken
                        ? new OperationCanceledException(stopping)
                        : new TaskCanceledException(),
                inSource: false
            )
        );

        Assert.Empty(alerts);
        Assert.True(execution.IsCompletedSuccessfully);
    }

    // The driver can report the cancelled open or begin as a failure of the database, and a source can
    // throw it before it returns its task.
    [Theory]
    [InlineData("outbox", false, false)]
    [InlineData("outbox", true, false)]
    [InlineData("outbox", true, true)]
    [InlineData("inbox", false, false)]
    [InlineData("inbox", true, false)]
    [InlineData("inbox", true, true)]
    [InlineData("due intents", false, false)]
    [InlineData("due intents", true, false)]
    [InlineData("due intents", true, true)]
    [InlineData("due-intent scopes", false, false)]
    [InlineData("due-intent scopes", true, false)]
    [InlineData("due-intent scopes", true, true)]
    [InlineData("recurring intents", false, false)]
    [InlineData("recurring intents", true, false)]
    [InlineData("recurring intents", true, true)]
    [InlineData("recurring generations", false, false)]
    [InlineData("recurring generations", true, false)]
    [InlineData("recurring generations", true, true)]
    [InlineData("retention", false, false)]
    [InlineData("retention", true, false)]
    [InlineData("retention", true, true)]
    [InlineData("retention list", false, false)]
    [InlineData("retention list", true, false)]
    [InlineData("retention list", true, true)]
    public async Task Worker_StoppedWhileItsSourceConnects_EndsWithoutALoggedFailure(
        string role,
        bool statement,
        bool beforeItsTask
    )
    {
        var (alerts, execution) = await StopDuringAsync(
            role,
            new(
                _ => statement ? new CancelledStatement() : new TaskCanceledException(),
                inSource: true,
                beforeItsTask
            )
        );

        Assert.Empty(alerts);
        Assert.True(execution.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    [InlineData("due intents")]
    [InlineData("due-intent scopes")]
    [InlineData("recurring intents")]
    [InlineData("recurring generations")]
    [InlineData("retention")]
    [InlineData("retention list")]
    public async Task Worker_WhoseSourceFailsWithoutADatabaseErrorAfterTheStop_LogsThatFailure(
        string role
    )
    {
        var failure = new InvalidOperationException("refused by the consumer");

        var (alerts, execution) = await StopDuringAsync(role, new(_ => failure, inSource: true));

        Assert.Same(failure, Assert.Single(alerts).Exception);
        AssertEndedInTheFailureDelay(execution);
    }

    // The dispatcher and the processor translate the cancellation of their own calls. What else
    // they throw tells the operator about an outcome that may not be stored, so the stop hides none
    // of it.
    [Theory]
    [InlineData("outbox", "completion", LogLevel.Critical)]
    [InlineData("outbox", "accounting", LogLevel.Critical)]
    [InlineData("outbox", "claim", LogLevel.Error)]
    [InlineData("outbox", "statement", LogLevel.Error)]
    [InlineData("inbox", "accounting", LogLevel.Critical)]
    [InlineData("inbox", "statement", LogLevel.Error)]
    [InlineData("due intents", "statement", LogLevel.Error)]
    [InlineData("recurring intents", "statement", LogLevel.Error)]
    [InlineData("retention", "statement", LogLevel.Error)]
    public async Task Worker_WhoseStepFailsWithADatabaseErrorAfterTheStop_LogsThatFailure(
        string role,
        string step,
        LogLevel level
    )
    {
        var statement = new CancelledStatement();
        Exception failure = (role, step) switch
        {
            (_, "statement") => statement,
            ("outbox", "completion") => new OutboxOutcomeNotConfirmedException(
                new(0, 0, 0),
                [new(Guid.NewGuid(), statement)],
                []
            ),
            ("outbox", "accounting") => new OutboxOutcomeNotConfirmedException(
                new(0, 0, 0),
                [],
                [new(Guid.NewGuid(), statement, statement)]
            ),
            ("outbox", "claim") => new OutboxClaimNotConfirmedException(
                [Guid.NewGuid()],
                statement
            ),
            _ => new InboxFailureAccountingException(
                "orders",
                "producer",
                Guid.NewGuid(),
                statement,
                statement
            ),
        };

        var (alerts, execution) = await StopDuringAsync(role, new(_ => failure, inSource: false));

        var alert = Assert.Single(alerts);
        Assert.Equal(level, alert.Level);
        // The entry of an unconfirmed outcome carries the failure of its message.
        Assert.Same(
            failure switch
            {
                OutboxOutcomeNotConfirmedException { CompletionFailures: [var completion] } =>
                    completion,
                OutboxOutcomeNotConfirmedException { AccountingFailures: [var accounting] } =>
                    accounting,
                _ => failure,
            },
            alert.Exception
        );
        AssertEndedInTheFailureDelay(execution);
    }

    // After a logged failure the worker waits before its next attempt. The stop cancels that wait,
    // which leaves the worker's task cancelled, and the host takes that as a normal end.
    private static void AssertEndedInTheFailureDelay(Task execution) =>
        Assert.True(execution.IsCanceled);

    // Stops the worker while the work waits, and returns the entries at Warning or above and the
    // worker's ended task.
    private static async Task<(LogEntry[] Alerts, Task Execution)> StopDuringAsync(
        string role,
        Work work
    )
    {
        using var logs = new RecordingLogs();
        await using var provider = Services(role, work, logs).BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            provider.GetRequiredService<IHostedService>()
        );
        await worker.StartAsync(Token);
        await work.Started.WaitAsync(Patience, Token);

        await worker.StopAsync(Token).WaitAsync(Patience, Token);

        return (
            [.. logs.Entries.Where(entry => entry.Level >= LogLevel.Warning)],
            worker.ExecuteTask!
        );
    }

    private static ServiceCollection Services(string role, Work work, RecordingLogs logs)
    {
        var services = new ServiceCollection();
        logs.Install(services);
        if (role == "outbox")
        {
            services.AddSingleton<IOutboxDispatcher<Store>>(work);
            services.AddSingleton<IOutboxConnectionSource<Store>>(work);
            services.AddOutboxWorker<Store>(new());
        }
        else if (role.StartsWith("due", StringComparison.Ordinal))
        {
            services.AddSingleton<IDueIntents<Store>>(work);
            services.AddSingleton<IInboxTransactionSource<Store>>(work);
            if (role == "due intents")
                services.AddDueIntentScopes<Store>(["orders"]);
            else
                services.AddSingleton<IDueIntentScopeSource<Store>>(work);

            services.AddDueIntentWorker<Store>(new());
        }
        else if (role.StartsWith("recurring", StringComparison.Ordinal))
        {
            services.AddSingleton<IRecurringIntents<Store>>(work);
            services.AddSingleton<IInboxTransactionSource<Store>>(work);
            if (role == "recurring intents")
                services.AddRecurringGenerations<Store>([Work.Generation]);
            else
                services.AddSingleton<IRecurringGenerationSource<Store>>(work);

            services.AddRecurringIntentWorker<Store>(new());
        }
        else if (role.StartsWith("retention", StringComparison.Ordinal))
        {
            services.AddSingleton<IOutboxRetention<Store>>(work);
            services.AddSingleton<IInboxTransactionSource<Store>>(work);
            if (role == "retention")
                services.AddOutboxRetentionRoutes<Store>([Work.Route]);
            else
                services.AddSingleton<IOutboxRetentionSource<Store>>(work);

            services.AddOutboxRetentionWorker<Store>(new() { IdleDelay = TimeSpan.FromHours(1) });
        }
        else
        {
            services.AddSingleton<IInboxProcessor<Store>>(work);
            services.AddSingleton<IInboxTransactionSource<Store>>(work);
            services.AddKeyedSingleton<IInboxHandler<Store>>("orders", work);
            services.AddInboxWorker<Store>("orders", new());
        }

        return services;
    }

    private sealed class Store;

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    // Waits until the worker stops, then fails: in the consumer's source or in the attempt after
    // it.
    private sealed class Work(
        Func<CancellationToken, Exception> failure,
        bool inSource,
        bool beforeItsTask = false
    )
        : IOutboxDispatcher<Store>,
            IOutboxConnectionSource<Store>,
            IInboxProcessor<Store>,
            IInboxTransactionSource<Store>,
            IInboxHandler<Store>,
            IDueIntents<Store>,
            IDueIntentScopeSource<Store>,
            IRecurringIntents<Store>,
            IRecurringGenerationSource<Store>,
            IOutboxRetention<Store>,
            IOutboxRetentionSource<Store>,
            IInboxTransaction
    {
        internal static OutboxRetentionRoute Route { get; } = new("orders", TimeSpan.FromDays(30));

        internal static RecurringGeneration Generation { get; } =
            new(
                new("orders", Guid.NewGuid(), Guid.NewGuid()),
                new IntervalRecurrenceCalendar(
                    "hourly-v1",
                    DateTimeOffset.UnixEpoch,
                    TimeSpan.FromHours(1)
                ),
                MissedOccurrences.Skip,
                new EnvelopeFactory(_ => throw new NotSupportedException())
            );

        private readonly TaskCompletionSource _started = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task Started => _started.Task;

        public DbTransaction Transaction => null!;

        public Task<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
            inSource
                ? CancelledAsync<DbConnection>(cancellationToken)
                : Task.FromResult<DbConnection>(null!);

        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken) =>
            inSource
                ? CancelledAsync<IInboxTransaction>(cancellationToken)
                : Task.FromResult<IInboxTransaction>(this);

        public Task<OutboxDispatchResult> DispatchAsync(
            DbConnection connection,
            int batchSize,
            CancellationToken cancellationToken
        ) => CancelledAsync<OutboxDispatchResult>(cancellationToken);

        public Task<InboxProcessingResult> ProcessAsync(
            DbTransaction transaction,
            string subscriptionKey,
            IInboxHandler<Store> handler,
            int batchSize,
            CancellationToken cancellationToken
        ) => CancelledAsync<InboxProcessingResult>(cancellationToken);

        public Task<IReadOnlyList<string>> ListScopesAsync(CancellationToken cancellationToken) =>
            inSource
                ? CancelledAsync<IReadOnlyList<string>>(cancellationToken)
                : Task.FromResult<IReadOnlyList<string>>(["orders"]);

        public Task<IReadOnlyList<Guid>> ReleaseAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset cutoff,
            int maxCount,
            CancellationToken cancellationToken
        ) => CancelledAsync<IReadOnlyList<Guid>>(cancellationToken);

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

        public Task<IReadOnlyList<RecurringGeneration>> ListGenerationsAsync(
            CancellationToken cancellationToken
        ) =>
            inSource
                ? CancelledAsync<IReadOnlyList<RecurringGeneration>>(cancellationToken)
                : Task.FromResult<IReadOnlyList<RecurringGeneration>>([Generation]);

        public Task<RecurrencePlan> PlanAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            IRecurrenceCalendar calendar,
            MissedOccurrences missed,
            DateTimeOffset observedAt,
            int maxExamined,
            IRecurrenceEnvelopeFactory envelopeFactory,
            CancellationToken cancellationToken
        ) => CancelledAsync<RecurrencePlan>(cancellationToken);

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

        public Task<IReadOnlyList<OutboxRetentionRoute>> ListRoutesAsync(
            CancellationToken cancellationToken
        ) =>
            inSource
                ? CancelledAsync<IReadOnlyList<OutboxRetentionRoute>>(cancellationToken)
                : Task.FromResult<IReadOnlyList<OutboxRetentionRoute>>([Route]);

        public Task<int> DeleteDispatchedBatchAsync(
            DbTransaction transaction,
            string routeKey,
            DateTimeOffset dispatchedBefore,
            int batchSize,
            CancellationToken cancellationToken
        ) => CancelledAsync<int>(cancellationToken);

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CommitAsync() => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private Task<T> CancelledAsync<T>(CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            if (!beforeItsTask)
                return CancelledTaskAsync<T>(cancellationToken);

            cancellationToken.WaitHandle.WaitOne(Patience);
            throw failure(cancellationToken);
        }

        private async Task<T> CancelledTaskAsync<T>(CancellationToken cancellationToken)
        {
            var stopped = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            await using (cancellationToken.Register(stopped.SetResult))
                await stopped.Task;

            throw failure(cancellationToken);
        }
    }
}
