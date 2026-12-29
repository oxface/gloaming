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
            IInboxTransaction
    {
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
