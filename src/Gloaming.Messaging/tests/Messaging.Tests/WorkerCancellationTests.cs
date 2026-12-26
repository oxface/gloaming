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
        var work = new Work(withItsToken);
        using var logs = new RecordingLogs();
        await using var provider = Services(role, work, logs).BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            provider.GetRequiredService<IHostedService>()
        );
        await worker.StartAsync(Token);
        await work.Started.WaitAsync(Patience, Token);

        await worker.StopAsync(Token).WaitAsync(Patience, Token);

        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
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

    // Waits until the worker stops, then throws a cancellation.
    private sealed class Work(bool withItsToken)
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
            Task.FromResult<DbConnection>(null!);

        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IInboxTransaction>(this);

        public Task<OutboxDispatchResult> DispatchNextAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => CancelledAsync<OutboxDispatchResult>(cancellationToken);

        public Task<InboxProcessingResult> ProcessNextAsync(
            DbTransaction transaction,
            string subscriptionKey,
            IInboxHandler<Store> handler,
            CancellationToken cancellationToken
        ) => CancelledAsync<InboxProcessingResult>(cancellationToken);

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CommitAsync() => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private async Task<T> CancelledAsync<T>(CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            var stopped = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            await using (cancellationToken.Register(stopped.SetResult))
                await stopped.Task;

            throw withItsToken
                ? new OperationCanceledException(cancellationToken)
                : new TaskCanceledException();
        }
    }
}
