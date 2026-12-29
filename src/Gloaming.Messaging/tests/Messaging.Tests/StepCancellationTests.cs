using System.Data;
using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Tests;

// What the caller of a dispatch or a processing step receives when it cancels while the publisher, the
// handler, a store or the driver runs, and that one fails with a database error. The code that failed
// can have thrown before it returned its task, as a method without async does. The dispatcher and the
// processor are the shipped sequences, over storage steps without a database.
[Collection(typeof(AttemptsOutsideInstrumentationTests))]
public sealed class StepCancellationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // CancellationBehaviour has the publisher and the handler that fail inside their task.
    public static TheoryData<string, bool> StepsAndMoments { get; } =
        new()
        {
            { "begin", true },
            { "begin", false },
            { "claim", true },
            { "claim", false },
            { "publish", true },
            { "lock", true },
            { "lock", false },
            { "savepoint", true },
            { "savepoint", false },
            { "handle", true },
        };

    [Theory]
    [MemberData(nameof(StepsAndMoments))]
    public async Task Step_CancelledAsItFails_ThrowsTheCallersCancellationAndRecordsNothing(
        string step,
        bool beforeItsTask
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var steps = new Steps(step, beforeItsTask, caller);

        var thrown = await Record.ExceptionAsync(() => RunAsync(steps, caller.Token));

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(steps.Failure, cancelled.InnerException);
        Assert.False(steps.Recorded);
    }

    // The publisher's and the handler's failure is charged instead of thrown.
    [Theory]
    [InlineData("begin", true)]
    [InlineData("begin", false)]
    [InlineData("claim", true)]
    [InlineData("claim", false)]
    [InlineData("lock", true)]
    [InlineData("lock", false)]
    [InlineData("savepoint", true)]
    [InlineData("savepoint", false)]
    public async Task Step_FailingWithoutCancellation_ThrowsThatFailure(
        string step,
        bool beforeItsTask
    )
    {
        var steps = new Steps(step, beforeItsTask, caller: null);

        var thrown = await Record.ExceptionAsync(() => RunAsync(steps, Token));

        Assert.Same(steps.Failure, thrown);
        Assert.False(steps.Recorded);
    }

    private static Task RunAsync(Steps steps, CancellationToken caller) =>
        steps.Failing is "begin" or "claim" or "publish"
            ? new Dispatcher(steps).DispatchAsync(new UnusedConnection(), 1, caller)
            : new Processor(steps).ProcessAsync(
                new Transaction(steps),
                "orders",
                steps,
                batchSize: 1,
                caller
            );

    private sealed class Store;

    private sealed class StatementFailure() : DbException("Operation cancelled by user.");

    // Lets every step succeed except one, which cancels the caller, if there is one to cancel, and
    // fails.
    private sealed class Steps(string failing, bool beforeItsTask, CancellationTokenSource? caller)
        : IMessagePublisher,
            IInboxHandler<Store>
    {
        public string Failing => failing;

        public Exception Failure { get; } = new StatementFailure();

        public bool Recorded { get; set; }

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
            RunAsync("publish", true);

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            RunAsync("handle", true);

        public Task<T> RunAsync<T>(string step, T result)
        {
            if (step != failing)
                return Task.FromResult(result);

            caller?.Cancel();

            return beforeItsTask ? throw Failure : FailAsync();

            async Task<T> FailAsync()
            {
                await Task.Yield();
                throw Failure;
            }
        }

        public Task<bool> RecordAsync()
        {
            Recorded = true;
            return Task.FromResult(true);
        }
    }

    private sealed class Dispatcher(Steps steps)
        : OutboxDispatcher<Store>(steps, new(), null, null, null)
    {
        protected override ValueTask<DbTransaction> BeginTransactionAsync(
            DbConnection connection,
            CancellationToken cancellationToken
        ) => new(steps.RunAsync<DbTransaction>("begin", new Transaction(steps)));

        protected override Task<IReadOnlyList<RetainedOutgoing>> ClaimAsync(
            DbTransaction transaction,
            Guid leaseToken,
            int batchSize,
            CancellationToken cancellationToken
        ) =>
            steps.RunAsync<IReadOnlyList<RetainedOutgoing>>(
                "claim",
                [
                    new(
                        Guid.NewGuid(),
                        "orders",
                        "placed",
                        1,
                        "{}",
                        null,
                        null,
                        null,
                        null,
                        null,
                        0,
                        0
                    ),
                ]
            );

        protected override async Task<IReadOnlySet<Guid>> CompleteAsync(
            DbTransaction transaction,
            IReadOnlyList<Guid> messageIds,
            Guid leaseToken
        ) => await steps.RecordAsync() ? messageIds.ToHashSet() : [];

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            Guid messageId,
            Guid leaseToken,
            AccountedFailure failure
        ) => steps.RecordAsync();
    }

    private sealed class Processor(Steps steps)
        : InboxProcessor<Store>(TimeSpan.Zero, failurePolicy: null, logger: null)
    {
        protected override void RequireLocking(DbTransaction transaction) { }

        protected override Task<IReadOnlyList<RetainedIncoming>> LockAsync(
            DbTransaction transaction,
            string subscriptionKey,
            int batchSize,
            CancellationToken cancellationToken
        ) =>
            steps.RunAsync<IReadOnlyList<RetainedIncoming>>(
                "lock",
                [
                    new(
                        "billing",
                        Guid.NewGuid(),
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
                    ),
                ]
            );

        protected override Task<bool> CompleteAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery
        ) => steps.RecordAsync();

        protected override Task<bool> RecordFailureAsync(
            DbTransaction transaction,
            string subscriptionKey,
            RetainedIncoming delivery,
            AccountedFailure failure
        ) => steps.RecordAsync();
    }

    private sealed class Transaction(Steps steps) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection { get; } = new UnusedConnection();

        public override Task SaveAsync(
            string savepointName,
            CancellationToken cancellationToken = default
        ) => steps.RunAsync("savepoint", true);

        public override void Commit() { }

        public override void Rollback() { }

        public override void Rollback(string savepointName) { }

        public override void Release(string savepointName) { }
    }
}
