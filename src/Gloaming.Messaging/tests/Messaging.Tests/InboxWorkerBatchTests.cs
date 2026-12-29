using System.Data.Common;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.Tests;

// The inbox worker's batch size: how many deliveries each attempt asks for, also after one that
// threw, and when the next attempt starts. InboxWorkerScopeTests has what a delivery's scope does.
public sealed class InboxWorkerBatchTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A recorded failure of one delivery is found work, so the next attempt follows at once.
    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task Worker_WithoutALargerBatchSize_ProcessesOneDeliveryAtATimeWithoutAPause(
        int? batchSize
    )
    {
        var steps = new Steps(new InboxProcessingResult(0, 1));

        Assert.Equal([Idle], await RunAsync(steps, batchSize, attempts: 2));

        Assert.Equal([1, 1], steps.Sizes);
    }

    [Theory]
    [InlineData(2, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(0, 2, true)]
    [InlineData(0, 1, true)]
    public async Task NextAttempt_AfterAStepOfALargerSize_WaitsOnlyWhenNothingWasProcessed(
        int processed,
        int failuresRecorded,
        bool pauses
    )
    {
        var steps = new Steps(new InboxProcessingResult(processed, failuresRecorded));

        Assert.Equal(pauses ? [Failure, Idle] : [Idle], await RunAsync(steps, 25, attempts: 2));

        Assert.Equal([25, 25], steps.Sizes);
    }

    // One delivery can end the transaction of every step that takes it, so the others get steps
    // without it. A step that finds nothing proves nothing about them and doesn't count, and one that
    // records a failure does.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_AfterAStepThatThrew_TakesOneDeliveryForAsManyStepsAsItsBatchSize(
        bool inTheCommit
    )
    {
        var found = new InboxProcessingResult(1, 0);
        var steps = new Steps(found, null, found, new(0, 0), found, new(0, 1), found)
        {
            ThrowsInTheCommit = inTheCommit,
        };

        await RunAsync(steps, 3, attempts: 8);

        Assert.Equal([3, 3, 1, 1, 1, 1, 3, 3], steps.Sizes);
    }

    [Fact]
    public async Task Worker_AfterASingleStepThatThrew_CountsItsSingleStepsAgain()
    {
        var found = new InboxProcessingResult(1, 0);
        var steps = new Steps(null, found, found, null, found, found, found, found);

        await RunAsync(steps, 3, attempts: 9);

        Assert.Equal([3, 1, 1, 1, 1, 1, 1, 3, 3], steps.Sizes);
    }

    // No delivery was taken, so none can be the cause.
    [Fact]
    public async Task Worker_AfterAFailureToBegin_KeepsItsBatchSize()
    {
        var steps = new Steps(new InboxProcessingResult(1, 0)) { FailsToBeginFirst = true };

        Assert.Equal([Failure, Idle], await RunAsync(steps, 3, attempts: 2));

        Assert.Equal([3, 3], steps.Sizes);
    }

    // Runs a worker until it has run the given number of steps and waits, and returns its waits.
    private static async Task<TimeSpan[]> RunAsync(Steps steps, int? batchSize, int attempts)
    {
        var clock = new TimerSignallingTimeProvider();
        var polling = new WorkerPollingOptions { IdleDelay = Idle, FailureDelay = Failure };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IInboxProcessor<Store>>(steps);
        services.AddSingleton<IInboxTransactionSource<Store>>(steps);
        services.AddInboxHandler<Store, UnusedHandler>("orders");
        if (batchSize is { } size)
            services.AddInboxWorker<Store>("orders", polling, size);
        else
            services.AddInboxWorker<Store>("orders", polling);

        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();
        var waits = new List<TimeSpan>();
        await worker.StartAsync(Token);
        try
        {
            while (true)
            {
                waits.Add(
                    await clock.TimerStartedAsync([Idle, Failure], Token).WaitAsync(Patience, Token)
                );
                if (steps.Sizes.Count >= attempts)
                    return [.. waits];

                clock.Advance(waits[^1]);
            }
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(Patience, Token);
        }
    }

    private sealed class Store;

    // Gives each step the next outcome, throws where that is null, and then finds nothing.
    private sealed class Steps(params InboxProcessingResult?[] outcomes)
        : IInboxProcessor<Store>,
            IInboxTransactionSource<Store>,
            IInboxTransaction
    {
        private bool _begun;
        private bool _commitFails;

        // What the worker asked each step for.
        public List<int> Sizes { get; } = [];

        public bool ThrowsInTheCommit { get; init; }

        public bool FailsToBeginFirst { get; init; }

        public DbTransaction Transaction { get; } = new UntouchableTransaction();

        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken)
        {
            bool fails = FailsToBeginFirst && !_begun;
            _begun = true;
            return fails
                ? Task.FromException<IInboxTransaction>(new IOException("no connection"))
                : Task.FromResult<IInboxTransaction>(this);
        }

        public Task<InboxProcessingResult> ProcessAsync(
            DbTransaction transaction,
            string subscriptionKey,
            IInboxHandler<Store> handler,
            int batchSize,
            CancellationToken cancellationToken
        )
        {
            Sizes.Add(batchSize);
            if (Sizes.Count > outcomes.Length)
                return Task.FromResult(new InboxProcessingResult(0, 0));

            if (outcomes[Sizes.Count - 1] is { } outcome)
                return Task.FromResult(outcome);

            _commitFails = ThrowsInTheCommit;
            return ThrowsInTheCommit
                ? Task.FromResult(new InboxProcessingResult(1, 0))
                : Task.FromException<InboxProcessingResult>(new IOException("the step threw"));
        }

        public Task CommitAsync()
        {
            bool fails = _commitFails;
            _commitFails = false;
            return fails
                ? Task.FromException(new IOException("the commit threw"))
                : Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class UnusedHandler : IInboxHandler<Store>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
