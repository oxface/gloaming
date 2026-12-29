using System.Data;
using System.Data.Common;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.StorageAuthoring;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// The scope that an inbox worker with a larger batch size gives each delivery. The worker and the
// processing step are the shipped ones, over a queue in memory.
[Collection(typeof(AttemptsOutsideInstrumentationTests))]
public sealed class InboxWorkerScopeTests
{
    private const string Subscription = "orders";

    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The handler is resolved after the join, so its constructor finds the services in the
    // transaction, and the scope is gone before the next delivery's opens.
    [Fact]
    public async Task Delivery_OfAStepOfSeveral_HasAScopeThatJoinsBeforeItsHandlerIsResolved()
    {
        var queue = new Queue("a", "b");

        Assert.Equal(Idle, await RunAsync(queue, batchSize: 10));

        Assert.Equal(
            [
                "begin",
                "lock 10",
                "join a",
                "resolve handler",
                "handle a",
                "dispose scope",
                "complete a",
                "join b",
                "resolve handler",
                "handle b",
                "dispose scope",
                "complete b",
                "commit",
            ],
            queue.Steps.Take(13)
        );
    }

    // A store without EF hands its handler the transaction with the delivery.
    [Fact]
    public async Task Delivery_OfAStoreWithoutAJoin_IsHandledInItsScope()
    {
        var queue = new Queue("a", "b") { HasJoin = false };

        Assert.Equal(Idle, await RunAsync(queue, batchSize: 10));

        Assert.Equal(["a", "b"], queue.Of("handle"));
        Assert.Equal(["a", "b"], queue.Of("complete"));
    }

    // A worker of size 1 resolves the handler in the step's own scope and needs no join, so what
    // that handler sees is what its transaction source left there.
    [Fact]
    public async Task Delivery_OfAWorkerOfSizeOne_IsHandledInTheStepsScopeWithoutAJoin()
    {
        var queue = new Queue("a");

        Assert.Equal(Idle, await RunAsync(queue, batchSize: 1));

        Assert.Equal(
            [
                "resolve handler",
                "begin",
                "lock 1",
                "handle a",
                "complete a",
                "commit",
                "dispose scope",
            ],
            queue.Steps.Take(7)
        );
    }

    // The failure is the worker's and not the delivery's. A failure record would be written and then
    // rolled back, but the policy would have been asked and the step would have logged it too.
    [Theory]
    [InlineData("join")]
    [InlineData("cancellation")]
    [InlineData("handler")]
    [InlineData("callback")]
    public async Task Delivery_WhoseScopeCannotBeSetUp_IsChargedNothingAndRollsBackTheStep(
        string failing
    )
    {
        Exception refusal =
            failing == "cancellation"
                ? new TaskCanceledException("a deadline of the join")
                : new InvalidOperationException("refused");
        var queue = new Queue("a", "b", "c")
        {
            OnJoin = name =>
            {
                if (name == "b" && failing != "handler")
                    throw refusal;
            },
            OnResolve = () =>
            {
                if (failing == "handler")
                    throw refusal;
            },
            OnHandle = token =>
            {
                // It outlives its handler, and cancelling the step runs it.
                if (failing == "callback")
                    token.Register(() => throw new ObjectDisposedException("left behind"));
            },
        };
        using var logs = new RecordingLogs();

        Assert.Equal(Failure, await RunAsync(queue, batchSize: 10, logs));

        Assert.Equal(failing == "handler" ? [] : ["a"], queue.Of("handle"));
        Assert.Empty(queue.Of("fail"));
        Assert.Empty(queue.Policy);
        Assert.Equal("rollback", queue.Steps[^1]);
        Assert.DoesNotContain("commit", queue.Steps);
        var entry = Assert.Single(logs.Alerts());
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Same(refusal, entry.Exception);
        // The delivery stays first in the queue, so the entry says which one it is.
        Assert.Equal(Subscription, entry.Values["SubscriptionKey"]);
        Assert.Equal("billing", entry.Values["ProducerKey"]);
        Assert.Equal(
            failing == "handler" ? "a" : "b",
            queue.Name((Guid)entry.Values["MessageId"]!)
        );
    }

    // At a size of 1 the scope ends after the commit, so its disposal can't change an outcome.
    [Fact]
    public async Task Delivery_WhoseScopeFailsToDispose_KeepsItsOutcomeAndIsLogged()
    {
        var fault = new IOException("disposal");
        var refused = new IOException("handler");
        var queue = new Queue("a", "refused") { OnDispose = () => throw fault, Refusal = refused };
        using var logs = new RecordingLogs();

        Assert.Equal(Failure, await RunAsync(queue, batchSize: 10, logs));

        Assert.Equal(["a"], queue.Of("complete"));
        Assert.Equal(["refused"], queue.Of("fail"));
        Assert.Same(refused, Assert.Single(queue.Policy));
        Assert.Equal("commit", queue.Steps[^1]);
        Assert.Equal([fault, fault, refused], logs.Alerts().Select(entry => entry.Exception!));
    }

    // A driver can report the cancelled join as a failure of the database.
    [Fact]
    public async Task Worker_StoppedDuringAJoin_EndsWithoutALoggedFailure()
    {
        var joining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new Queue("a")
        {
            OnJoinAsync = async token =>
            {
                joining.SetResult();
                await Task.Delay(Timeout.Infinite, token)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw new CancelledStatement();
            },
        };
        using var logs = new RecordingLogs();
        await using var provider = Services(queue, 10, new(), logs).BuildServiceProvider();
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            provider.GetRequiredService<IHostedService>()
        );
        await worker.StartAsync(Token);
        await joining.Task.WaitAsync(Patience, Token);

        await worker.StopAsync(Token).WaitAsync(Patience, Token);

        Assert.Empty(logs.Alerts());
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    // Runs a worker until its first wait, and returns that wait. The steps begin with the first
    // attempt.
    private static async Task<TimeSpan> RunAsync(
        Queue queue,
        int batchSize,
        RecordingLogs? logs = null
    )
    {
        var clock = new TimerSignallingTimeProvider();
        await using var provider = Services(queue, batchSize, clock, logs).BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();
        await worker.StartAsync(Token);
        try
        {
            return await clock.TimerStartedAsync([Idle, Failure], Token).WaitAsync(Patience, Token);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(Patience, Token);
        }
    }

    private static ServiceCollection Services(
        Queue queue,
        int batchSize,
        TimerSignallingTimeProvider clock,
        RecordingLogs? logs
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        logs?.Install(services);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(queue);
        services.AddSingleton<IInboxFailurePolicy<Store>, Policy>();
        services.AddSingleton<IInboxProcessor<Store>, Processor>();
        services.AddSingleton<IInboxTransactionSource<Store>, Source>();
        services.AddScoped<ScopeMark>();
        services.AddInboxHandler<Store, Handler>(Subscription);
        if (queue.HasJoin)
            services.AddScoped<IInboxTransactionJoin<Store>, Join>();

        services.AddInboxWorker<Store>(
            Subscription,
            new() { IdleDelay = Idle, FailureDelay = Failure },
            batchSize
        );
        return services;
    }

    private sealed class Store;

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    // The deliveries by name, which one commit ends, and what the worker's attempts do in order. The
    // handler refuses "refused".
    private sealed class Queue(params string[] names)
    {
        private readonly Dictionary<string, Guid> _ids = names.ToDictionary(
            name => name,
            _ => Guid.NewGuid()
        );
        private bool _committed;

        public List<string> Steps { get; } = [];

        // The scopes that resolved a handler. The first is the one in which the worker checks its
        // registrations as it starts.
        public int Scopes { get; set; }

        // What the failure policy was asked about.
        public List<Exception> Policy { get; } = [];

        public bool HasJoin { get; init; } = true;

        public Action<string> OnJoin { get; init; } = _ => { };

        public Func<CancellationToken, Task> OnJoinAsync { get; init; } = _ => Task.CompletedTask;

        public Action OnResolve { get; init; } = () => { };

        public Action<CancellationToken> OnHandle { get; init; } = _ => { };

        public Action OnDispose { get; init; } = () => { };

        public Exception Refusal { get; init; } = new IOException("handler");

        // The names that follow a verb.
        public string[] Of(string verb) =>
            [
                .. Steps
                    .Where(step => step.StartsWith(verb + " ", StringComparison.Ordinal))
                    .Select(step => step[(verb.Length + 1)..]),
            ];

        public string Name(Guid id) => _ids.Single(pair => pair.Value == id).Key;

        public IReadOnlyList<RetainedIncoming> Lock(int batchSize)
        {
            Steps.Add($"lock {batchSize}");
            return _committed
                ? []
                :
                [
                    .. names
                        .Take(batchSize)
                        .Select(name => new RetainedIncoming(
                            "billing",
                            _ids[name],
                            0,
                            0,
                            "placed",
                            1,
                            "{}",
                            null,
                            null,
                            null,
                            null,
                            null
                        )),
                ];
        }

        public void Commit()
        {
            Steps.Add("commit");
            _committed = true;
        }
    }

    // A scoped service of the handler, which the scope disposes.
    private sealed class ScopeMark(Queue queue) : IDisposable
    {
        public bool AtStartup { get; } = ++queue.Scopes == 1;

        public void Dispose()
        {
            if (AtStartup)
                return;

            queue.Steps.Add("dispose scope");
            queue.OnDispose();
        }
    }

    private sealed class Handler : IInboxHandler<Store>
    {
        private readonly Queue _queue;

        public Handler(Queue queue, ScopeMark scope)
        {
            _queue = queue;
            if (scope.AtStartup)
                return;

            queue.Steps.Add("resolve handler");
            queue.OnResolve();
        }

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            string name = _queue.Name(delivery.Message.MessageId);
            _queue.Steps.Add("handle " + name);
            _queue.OnHandle(cancellationToken);
            return name == "refused" ? Task.FromException(_queue.Refusal) : Task.CompletedTask;
        }
    }

    private sealed class Join(Queue queue) : IInboxTransactionJoin<Store>
    {
        public Task JoinAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            string name = queue.Name(delivery.Message.MessageId);
            queue.Steps.Add("join " + name);
            queue.OnJoin(name);
            return queue.OnJoinAsync(cancellationToken);
        }
    }

    private sealed class Policy(Queue queue) : IInboxFailurePolicy<Store>
    {
        public FailureDecision Decide(InboxFailure failure)
        {
            queue.Policy.Add(failure.Exception);
            return new FailureDecision.RetryAfter(TimeSpan.Zero, "refused");
        }
    }

    private sealed class Source(Queue queue) : IInboxTransactionSource<Store>
    {
        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken)
        {
            queue.Steps.Add("begin");
            return Task.FromResult<IInboxTransaction>(new StepTransaction(queue));
        }
    }

    // Disposal without a commit rolls back.
    private sealed class StepTransaction(Queue queue) : IInboxTransaction
    {
        private bool _committed;

        public DbTransaction Transaction { get; } = new OpenTransaction();

        public Task CommitAsync()
        {
            queue.Commit();
            _committed = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (!_committed)
                queue.Steps.Add("rollback");

            return ValueTask.CompletedTask;
        }
    }

    private sealed class OpenTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection { get; } = new UnusedConnection();

        public override void Commit() => throw new NotSupportedException();

        public override void Rollback() => throw new NotSupportedException();

        public override void Save(string savepointName) { }

        public override void Rollback(string savepointName) { }

        public override void Release(string savepointName) { }
    }

    private sealed class Processor(
        Queue queue,
        IInboxFailurePolicy<Store> policy,
        ILogger<Processor> logger
    ) : InboxProcessor<Store>(TimeSpan.Zero, policy, logger)
    {
        protected override void RequireLocking(DbTransaction transaction) { }

        protected override Task<IReadOnlyList<RetainedIncoming>> LockAsync(
            DbTransaction transaction,
            string subscriptionKey,
            int batchSize,
            CancellationToken cancellationToken
        ) => Task.FromResult(queue.Lock(batchSize));

        protected override Task<bool> CompleteAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery
        )
        {
            queue.Steps.Add("complete " + queue.Name(delivery.MessageId));
            return Task.FromResult(true);
        }

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery,
            AccountedFailure failure
        )
        {
            queue.Steps.Add("fail " + queue.Name(delivery.MessageId));
            return Task.FromResult(true);
        }
    }
}
