using System.Data.Common;
using System.Text.Json;
using Gloaming.Agents.TestSupport;
using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Gloaming.Agents.Tests;

// Every entry point applies the same turn rule. "resume" answers a pending request whose
// response reaches the executor under test; an inert instance of the same executor type
// takes its place in the preceding start, so the restored graph matches the checkpoint.
public sealed class WorkflowExecutionTests
{
    public static TheoryData<string> Entries => ["checkpoint-free", "start", "resume"];

    public static TheoryData<string, bool> EntriesAndFlags =>
        new MatrixTheoryData<string, bool>(["checkpoint-free", "start", "resume"], [false, true]);

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task Turn_WhenTheCallerDeadlinePasses_SignalsTheExecutorBeforeItReturnsAndEndsCancelled(
        string entry
    )
    {
        var token = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var executor = new HeldExecutor();
        var bound = TimeSpan.FromSeconds(10);
        var turn = Turn(entry, executor, () => new HeldExecutor(), null, deadline.Token);

        Exception? completion;
        try
        {
            await executor.Entered.Task.WaitAsync(bound, token);
            deadline.CancelAfter(TimeSpan.FromMilliseconds(50));
            await executor.CancellationRequested.Task.WaitAsync(bound, token);
            // Give a turn that does not wait for the executor the time to end.
            await Assert.ThrowsAsync<TimeoutException>(() =>
                turn.WaitAsync(TimeSpan.FromMilliseconds(250), token)
            );
        }
        finally
        {
            executor.Release.TrySetResult();
            completion = await Record.ExceptionAsync(() => turn.WaitAsync(bound, token));
        }

        Assert.IsAssignableFrom<OperationCanceledException>(completion);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task ExecutorFailure_InATurn_IsWrappedWithItsExecutorId(string entry)
    {
        var failure = new InvalidOperationException("native executor failure");
        var observed = new RecordedEvents();

        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                new LifecycleExecutor(failure),
                () => new LifecycleExecutor(null),
                observed,
                TestContext.Current.CancellationToken
            )
        );

        var nativeFailure = Assert.Single(observed.Events.OfType<ExecutorFailedEvent>());
        var turnFailure = Assert.IsType<WorkflowTurnFailedException>(thrown);
        Assert.Same(nativeFailure.Data, turnFailure.InnerException);
        Assert.Same(failure, turnFailure.InnerException);
        Assert.Equal("lifecycle", turnFailure.ExecutorId);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task WorkflowFailure_ReportedWithoutAnException_IsATurnFailureWithNoInnerExceptionOrExecutorId(
        string entry
    )
    {
        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                new ReportingExecutor(),
                () => new ReportingExecutor(report: false),
                null,
                TestContext.Current.CancellationToken
            )
        );

        var turnFailure = Assert.IsType<WorkflowTurnFailedException>(thrown);
        Assert.Null(turnFailure.InnerException);
        Assert.Null(turnFailure.ExecutorId);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task ExecutorCancellation_WithoutCallerCancellation_IsWrappedInATurnFailure(
        string entry
    )
    {
        var failure = new OperationCanceledException("executor-owned timeout");

        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                new LifecycleExecutor(failure),
                () => new LifecycleExecutor(null),
                null,
                TestContext.Current.CancellationToken
            )
        );

        var turnFailure = Assert.IsType<WorkflowTurnFailedException>(thrown);
        Assert.Same(failure, turnFailure.InnerException);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task Turn_OnCallerCancellation_SurfacesAsTheCallersCancellation(string entry)
    {
        var token = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var bound = TimeSpan.FromSeconds(10);
        var executor = new CooperativeExecutor();
        var turn = Turn(entry, executor, () => new CooperativeExecutor(), null, caller.Token);

        await executor.Entered.Task.WaitAsync(bound, token);
        await caller.CancelAsync();
        var completion = await Record.ExceptionAsync(() => turn.WaitAsync(bound, token));

        var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(completion);
        Assert.Equal(caller.Token, cancellation.CancellationToken);
    }

    // The pinned MAF version ends the event stream on caller cancellation instead of reporting
    // the executor's cancellation as a failure, so the observer cancels the caller just before
    // the turn inspects the reported failure.
    [Theory]
    [InlineData("checkpoint-free", false)]
    [InlineData("start", false)]
    [InlineData("start", true)]
    [InlineData("resume", false)]
    [InlineData("resume", true)]
    public async Task Turn_WithACancelledStatementOrAnotherTokenReportedAfterTheCallerCancels_SurfacesAsTheCallersCancellation(
        string entry,
        bool statement
    )
    {
        Exception failure = statement
            ? new CancelledStatement()
            : new OperationCanceledException(new CancellationToken(canceled: true));

        var (caller, thrown) = await FailAfterCancellationAsync(entry, failure);

        var cancellation = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller, cancellation.CancellationToken);
        Assert.Same(
            failure,
            statement
                ? Assert
                    .IsType<WorkflowTurnFailedException>(cancellation.InnerException)
                    .InnerException
                : cancellation.InnerException
        );
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task ExecutorFailure_WithoutADatabaseErrorAfterTheCallerCancels_IsKeptAsTheTurnFailure(
        string entry
    )
    {
        var failure = new InvalidOperationException("native executor failure");

        var (_, thrown) = await FailAfterCancellationAsync(entry, failure);

        Assert.Same(failure, Assert.IsType<WorkflowTurnFailedException>(thrown).InnerException);
    }

    // A turn that stores nothing does no database work, so the error is the executor's own.
    [Fact]
    public async Task CheckpointFreeTurn_WithADatabaseErrorReportedAfterTheCallerCancels_IsKeptAsTheTurnFailure()
    {
        var failure = new CancelledStatement();

        var (_, thrown) = await FailAfterCancellationAsync("checkpoint-free", failure);

        Assert.Same(failure, Assert.IsType<WorkflowTurnFailedException>(thrown).InnerException);
    }

    // The store gets the turn's token, and MAF lets what a restore throws through.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_WhoseCheckpointStoreReportsTheCancellationItsOwnWay_ThrowsTheCallersCancellation(
        bool statement
    )
    {
        Exception failure = statement
            ? new CancelledStatement()
            : new OperationCanceledException(new CancellationToken(canceled: true));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            NativeWorkflowExecution.ResumeAsync<string, string>(
                Pending(new LifecycleExecutor(null)),
                new("session", "checkpoint"),
                new FailingStore(caller, failure),
                "request",
                "input",
                cancellationToken: caller.Token
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    public static TheoryData<string, string> CheckpointWrites { get; } =
        new MatrixTheoryData<string, string>(["start", "resume"], ["first", "middle", "last"]);

    // MAF drops a cancellation that a superstep ends with, and a checkpoint is written in one.
    [Theory]
    [MemberData(nameof(CheckpointWrites))]
    public async Task CheckpointWrite_CancelledWithoutTheCaller_IsATurnFailureWithTheStoresException(
        string entry,
        string write
    )
    {
        var failure = new OperationCanceledException("store-owned timeout");

        var thrown = await FailWriteAsync(
            entry,
            write,
            () => Task.FromException(failure),
            null,
            TestContext.Current.CancellationToken
        );

        var turnFailure = Assert.IsType<WorkflowTurnFailedException>(thrown);
        Assert.Same(failure, turnFailure.InnerException);
        Assert.Null(turnFailure.ExecutorId);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("resume")]
    public async Task CheckpointWrite_CancelledBeforeTheStoreReturnsItsTask_IsATurnFailureWithTheStoresException(
        string entry
    )
    {
        var failure = new TaskCanceledException("store-owned timeout");

        var thrown = await FailWriteAsync(
            entry,
            "last",
            () => throw failure,
            null,
            TestContext.Current.CancellationToken
        );

        var turnFailure = Assert.IsType<WorkflowTurnFailedException>(thrown);
        Assert.Same(failure, turnFailure.InnerException);
        Assert.Null(turnFailure.ExecutorId);
    }

    // MAF can end the events before it reports the store's exception, so only the caller's
    // cancellation is certain.
    [Theory]
    [MemberData(nameof(CheckpointWrites))]
    public async Task CheckpointWrite_CancelledByTheCaller_SurfacesAsTheCallersCancellation(
        string entry,
        string write
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        var thrown = await FailWriteAsync(
            entry,
            write,
            async () =>
            {
                await caller.CancelAsync();
                throw new OperationCanceledException(caller.Token);
            },
            null,
            caller.Token
        );

        var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancellation.CancellationToken);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("resume")]
    public async Task CheckpointWrite_ReportedCancelledAsTheCallerCancels_SurfacesAsTheCallersCancellation(
        string entry
    )
    {
        var failure = new OperationCanceledException("store-owned timeout");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        var thrown = await FailWriteAsync(
            entry,
            "last",
            () => Task.FromException(failure),
            new CancellingObserver(caller),
            caller.Token
        );

        var cancellation = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancellation.CancellationToken);
        Assert.Same(failure, cancellation.InnerException);
    }

    // The events of a halted turn end like those of a turn whose last checkpoint was lost.
    [Theory]
    [InlineData("start")]
    [InlineData("resume")]
    public async Task Halt_WithAWorkingStore_ReturnsTheEventsOfTheTurn(string entry)
    {
        var events = await Turn(
            entry,
            new HaltingExecutor(),
            () => new HaltingExecutor(),
            null,
            TestContext.Current.CancellationToken
        );

        Assert.IsType<SuperStepStartedEvent>(events.OfType<SuperStepEvent>().Last());
    }

    private static async Task<(
        CancellationToken Caller,
        Exception? Thrown
    )> FailAfterCancellationAsync(string entry, Exception failure)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                new LifecycleExecutor(failure),
                () => new LifecycleExecutor(null),
                new CancellingObserver(caller),
                caller.Token
            )
        );
        return (caller.Token, thrown);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task ObserverException_InATurn_PropagatesUnchanged(string entry)
    {
        var failure = new InvalidOperationException("observer failure");

        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                new LifecycleExecutor(null),
                () => new LifecycleExecutor(null),
                new ThrowingObserver(failure),
                TestContext.Current.CancellationToken
            )
        );

        Assert.Same(failure, thrown);
    }

    // The observer gets no token, so its own failure is never the caller's cancellation.
    [Theory]
    [MemberData(nameof(EntriesAndFlags))]
    public async Task ObserverException_AfterTheCallerCancels_PropagatesUnchanged(
        string entry,
        bool statement
    )
    {
        Exception failure = statement
            ? new CancelledStatement()
            : new OperationCanceledException(new CancellationToken(canceled: true));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                new LifecycleExecutor(null),
                () => new LifecycleExecutor(null),
                new ThrowingObserver(failure, caller),
                caller.Token
            )
        );

        Assert.Same(failure, thrown);
    }

    [Theory]
    [MemberData(nameof(EntriesAndFlags))]
    public async Task ExecutorFailure_WhenTheTurnRequestsCancellation_IsKeptAsTheTurnFailure(
        string entry,
        bool throwOnCancel
    )
    {
        var token = TestContext.Current.CancellationToken;
        var bound = TimeSpan.FromSeconds(10);
        var executor = new FailingCancellationExecutor(throwOnCancel);
        var observed = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var turn = Turn(
            entry,
            executor,
            () => new FailingCancellationExecutor(false),
            new FailureObserver(observed),
            token
        );

        Exception original;
        Exception? completion;
        try
        {
            original = await observed.Task.WaitAsync(bound, token);
            await executor.CancellationRequested.Task.WaitAsync(bound, token);
            Assert.False(turn.IsCompleted);
        }
        finally
        {
            executor.ReleaseFinalization.TrySetResult();
            completion = await Record.ExceptionAsync(() =>
                turn.WaitAsync(bound, CancellationToken.None)
            );
        }

        Assert.Same(executor.Failure, original.GetBaseException());
        Assert.Same(
            original,
            Assert.IsType<WorkflowTurnFailedException>(completion).InnerException
        );
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task ExecutorFailure_FollowedByADisposalFailure_IsKeptAsTheTurnFailure(
        string entry
    )
    {
        var failure = new InvalidOperationException("native executor failure");
        var executor = new LifecycleExecutor(
            failure,
            new InvalidOperationException("cleanup failure")
        );

        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                executor,
                () => new LifecycleExecutor(null),
                null,
                TestContext.Current.CancellationToken
            )
        );

        Assert.True(executor.Disposed);
        Assert.Same(failure, Assert.IsType<WorkflowTurnFailedException>(thrown).InnerException);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task DisposalFailure_AfterASuccessfulTurn_PropagatesUnchanged(string entry)
    {
        var failure = new InvalidOperationException("cleanup failure");
        var executor = new LifecycleExecutor(null, failure);

        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                executor,
                () => new LifecycleExecutor(null),
                null,
                TestContext.Current.CancellationToken
            )
        );

        Assert.True(executor.Disposed);
        Assert.Same(failure, thrown);
    }

    [Theory]
    [MemberData(nameof(EntriesAndFlags))]
    public async Task Turn_DuringExecutorDisposal_AwaitsItAndIsCancelledOnlyIfTheCallerCancels(
        string entry,
        bool cancelDuringDisposal
    )
    {
        var token = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var bound = TimeSpan.FromSeconds(10);
        var executor = new HeldDisposalExecutor();
        var turn = Turn(
            entry,
            executor,
            () => new HeldDisposalExecutor(hold: false),
            null,
            caller.Token
        );

        Exception? completion;
        try
        {
            await executor.DisposalEntered.Task.WaitAsync(bound, token);
            if (cancelDuringDisposal)
                caller.Cancel();

            Assert.False(turn.IsCompleted);
        }
        finally
        {
            executor.ReleaseDisposal.TrySetResult();
            completion = await Record.ExceptionAsync(() =>
                turn.WaitAsync(bound, CancellationToken.None)
            );
        }

        if (cancelDuringDisposal)
        {
            var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(completion);
            Assert.Equal(caller.Token, cancellation.CancellationToken);
            Assert.True(turn.IsCanceled);
        }
        else
        {
            Assert.Null(completion);
            Assert.NotEmpty(await turn);
        }
    }

    [Fact]
    public async Task Resume_WithAnUnknownRequestIdOfThePendingType_IsRejected()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new MemoryCheckpointStore();
        var waiting = await NativeWorkflowExecution.StartAsync(
            Pending(new LifecycleExecutor(null)),
            "input",
            store,
            cancellationToken: token
        );
        var pending = waiting.PendingRequest<string>();
        Assert.NotNull(pending);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeWorkflowExecution.ResumeAsync<string, string>(
                Pending(new LifecycleExecutor(null)),
                pending.Checkpoint,
                store,
                "unknown-request",
                "input",
                cancellationToken: token
            )
        );
    }

    // Runs a turn of several supersteps whose chosen checkpoint write ends as fail does. A first run
    // with a working store counts the writes.
    private static async Task<Exception?> FailWriteAsync(
        string entry,
        string write,
        Func<Task> fail,
        IWorkflowEventObserver? observer,
        CancellationToken cancellationToken
    )
    {
        var working = await PrepareAsync();
        int before = working.Store.Writes;
        await working.Run(null, TestContext.Current.CancellationToken);
        int writes = working.Store.Writes - before;
        Assert.True(writes >= 3);
        int failing =
            before
            + write switch
            {
                "first" => 1,
                "middle" => 2,
                "last" => writes,
                _ => throw new ArgumentOutOfRangeException(nameof(write)),
            };

        var (store, run) = await PrepareAsync();
        store.BeforeWrite = number => number == failing ? fail() : Task.CompletedTask;
        var thrown = await Record.ExceptionAsync(() => run(observer, cancellationToken));

        Assert.True(store.Writes >= failing);
        return thrown;

        async Task<(
            MemoryCheckpointStore Store,
            Func<IWorkflowEventObserver?, CancellationToken, Task> Run
        )> PrepareAsync()
        {
            var store = new MemoryCheckpointStore();
            if (entry == "start")
                return (store, (observer, token) => StartAsync(store, observer, token));

            var waiting = await StartAsync(store, null, TestContext.Current.CancellationToken);
            var pending = waiting.PendingRequest<string>();
            Assert.NotNull(pending);
            return (store, (observer, token) =>
                NativeWorkflowExecution.ResumeAsync<string, string>(
                    Steps(),
                    pending.Checkpoint,
                    store,
                    pending.RequestId,
                    "input",
                    observer,
                    cancellationToken: token
                )
            );
        }

        static Task<IReadOnlyList<WorkflowEvent>> StartAsync(
            MemoryCheckpointStore store,
            IWorkflowEventObserver? observer,
            CancellationToken token
        ) =>
            NativeWorkflowExecution.StartAsync(
                Steps(),
                "input",
                store,
                observer,
                cancellationToken: token
            );

        // Three supersteps up to the request, and at least three after the answer.
        static Workflow Steps()
        {
            var first = new Relay("first");
            var second = new Relay("second");
            var port = RequestPort.Create<string, string>("answer");
            var third = new Relay("third");
            var fourth = new Relay("fourth");
            return new WorkflowBuilder(first)
                .AddEdge(first, second)
                .AddEdge(second, port)
                .AddEdge(port, third)
                .AddEdge(third, fourth)
                .Build();
        }
    }

    private static async Task<IReadOnlyList<WorkflowEvent>> Turn<TExecutor>(
        string entry,
        TExecutor executor,
        Func<TExecutor> inert,
        IWorkflowEventObserver? observer,
        CancellationToken cancellationToken
    )
        where TExecutor : Executor<string>
    {
        switch (entry)
        {
            case "checkpoint-free":
                return await NativeWorkflowExecution.StartWithoutCheckpointsAsync(
                    new WorkflowBuilder(executor).Build(),
                    "input",
                    observer,
                    cancellationToken
                );
            case "start":
                return await NativeWorkflowExecution.StartAsync(
                    new WorkflowBuilder(executor).Build(),
                    "input",
                    new MemoryCheckpointStore(),
                    observer,
                    cancellationToken: cancellationToken
                );
            case "resume":
                var store = new MemoryCheckpointStore();
                var waiting = await NativeWorkflowExecution.StartAsync(
                    Pending(inert()),
                    "input",
                    store,
                    cancellationToken: TestContext.Current.CancellationToken
                );
                var pending = waiting.PendingRequest<string>();
                Assert.NotNull(pending);
                return await NativeWorkflowExecution.ResumeAsync<string, string>(
                    Pending(executor),
                    pending.Checkpoint,
                    store,
                    pending.RequestId,
                    "input",
                    observer,
                    cancellationToken: cancellationToken
                );
            default:
                throw new ArgumentOutOfRangeException(nameof(entry));
        }
    }

    private static Workflow Pending(Executor<string> next)
    {
        var ask = new Ask();
        var port = RequestPort.Create<string, string>("answer");
        return new WorkflowBuilder(ask).AddEdge(ask, port).AddEdge(port, next).Build();
    }

    [SendsMessage(typeof(string))]
    private sealed class Ask() : Executor<string>("ask")
    {
        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => context.SendMessageAsync(input, cancellationToken: cancellationToken);
    }

    [SendsMessage(typeof(string))]
    private sealed class Relay(string id) : Executor<string>(id)
    {
        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => context.SendMessageAsync(input, cancellationToken: cancellationToken);
    }

    private sealed class HaltingExecutor() : Executor<string>("halting")
    {
        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => context.RequestHaltAsync();
    }

    private sealed class FailureObserver(TaskCompletionSource<Exception> observed)
        : IWorkflowEventObserver
    {
        public void OnEvent(WorkflowEvent workflowEvent)
        {
            if (workflowEvent is ExecutorFailedEvent { Data: { } failure })
                observed.TrySetResult(failure);
        }
    }

    private sealed class ThrowingObserver(Exception failure, CancellationTokenSource? caller = null)
        : IWorkflowEventObserver
    {
        public void OnEvent(WorkflowEvent workflowEvent)
        {
            caller?.Cancel();
            throw failure;
        }
    }

    private sealed class CancellingObserver(CancellationTokenSource caller) : IWorkflowEventObserver
    {
        public void OnEvent(WorkflowEvent workflowEvent)
        {
            if (workflowEvent is ExecutorFailedEvent or WorkflowErrorEvent)
                caller.Cancel();
        }
    }

    // Cancels the caller while it reads the checkpoint, then fails.
    private sealed class FailingStore(CancellationTokenSource caller, Exception failure)
        : JsonCheckpointStore
    {
        public override ValueTask<CheckpointInfo> CreateCheckpointAsync(
            string sessionId,
            JsonElement value,
            CheckpointInfo? parent = null
        ) => throw new NotSupportedException();

        public override async ValueTask<JsonElement> RetrieveCheckpointAsync(
            string sessionId,
            CheckpointInfo key
        )
        {
            await caller.CancelAsync();
            throw failure;
        }

        public override ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(
            string sessionId,
            CheckpointInfo? withParent = null
        ) => ValueTask.FromResult<IEnumerable<CheckpointInfo>>([]);
    }

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    // Reports a workflow-level failure that carries no exception.
    private sealed class ReportingExecutor(bool report = true) : Executor<string>("reporting")
    {
        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) =>
            report
                ? context.AddEventAsync(new WorkflowErrorEvent(null), cancellationToken)
                : ValueTask.CompletedTask;
    }

    // Waits on the native token, so cancellation surfaces from the executor itself.
    private sealed class CooperativeExecutor() : Executor<string>("cooperative")
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private sealed class HeldDisposalExecutor(bool hold = true)
        : Executor<string>("held-disposal"),
            IAsyncDisposable
    {
        public TaskCompletionSource DisposalEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDisposal { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => ValueTask.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            if (!hold)
                return;

            DisposalEntered.TrySetResult();
            await ReleaseDisposal.Task;
        }
    }

    private sealed class FailingCancellationExecutor(bool throwOnCancel)
        : Executor<string>("failing-cancellation")
    {
        private CancellationTokenRegistration _registration;

        public Exception Failure { get; } =
            new InvalidOperationException("native executor failure");
        public TaskCompletionSource CancellationRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFinalization { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            _registration = cancellationToken.Register(() =>
            {
                CancellationRequested.TrySetResult();
                if (throwOnCancel)
                    throw new InvalidOperationException("cancellation callback failure");
            });
            return ValueTask.FromException(Failure);
        }

        protected override async ValueTask OnMessageDeliveryFinishedAsync(
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            // Keep the native cancellation callback registered until the turn requests cancellation.
            await ReleaseFinalization.Task;
            await _registration.DisposeAsync();
        }
    }

    private sealed class LifecycleExecutor(Exception? failure, Exception? cleanupFailure = null)
        : Executor<string>("lifecycle"),
            IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => failure is null ? ValueTask.CompletedTask : ValueTask.FromException(failure);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return cleanupFailure is null
                ? ValueTask.CompletedTask
                : ValueTask.FromException(cleanupFailure);
        }
    }

    private sealed class HeldExecutor() : Executor<string>("held")
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            using var registration = cancellationToken.Register(() =>
                CancellationRequested.TrySetResult()
            );
            Entered.TrySetResult();
            await Release.Task;
        }
    }
}
