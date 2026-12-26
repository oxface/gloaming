using Gloaming.Agents.TestSupport;
using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI.Workflows;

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
    // the turn inspects a reported cancellation.
    [Theory]
    [MemberData(nameof(Entries))]
    public async Task Turn_WithACancellationReportedAfterTheCallerCancels_SurfacesAsTheCallersCancellation(
        string entry
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                new LifecycleExecutor(new OperationCanceledException()),
                () => new LifecycleExecutor(null),
                new CancellingObserver(caller),
                caller.Token
            )
        );

        var cancellation = Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancellation.CancellationToken);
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
        var checkpoints = CheckpointManager.CreateInMemory();
        var waiting = await NativeWorkflowExecution.StartAsync(
            Pending(new LifecycleExecutor(null)),
            "input",
            checkpoints,
            cancellationToken: token
        );
        var head = waiting.OfType<SuperStepCompletedEvent>().Last().CompletionInfo!.Checkpoint!;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeWorkflowExecution.ResumeAsync<string, string>(
                Pending(new LifecycleExecutor(null)),
                head,
                checkpoints,
                "unknown-request",
                "input",
                cancellationToken: token
            )
        );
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
                    CheckpointManager.CreateInMemory(),
                    observer,
                    cancellationToken
                );
            case "resume":
                var checkpoints = CheckpointManager.CreateInMemory();
                var waiting = await NativeWorkflowExecution.StartAsync(
                    Pending(inert()),
                    "input",
                    checkpoints,
                    cancellationToken: TestContext.Current.CancellationToken
                );
                var request = waiting.OfType<RequestInfoEvent>().Single().Request;
                var head = waiting
                    .OfType<SuperStepCompletedEvent>()
                    .Last()
                    .CompletionInfo?.Checkpoint
                    ?? throw new InvalidOperationException("No checkpoint completed.");
                return await NativeWorkflowExecution.ResumeAsync<string, string>(
                    Pending(executor),
                    head,
                    checkpoints,
                    request.RequestId,
                    "input",
                    observer,
                    cancellationToken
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

    private sealed class FailureObserver(TaskCompletionSource<Exception> observed)
        : IWorkflowEventObserver
    {
        public void OnEvent(WorkflowEvent workflowEvent)
        {
            if (workflowEvent is ExecutorFailedEvent { Data: { } failure })
                observed.TrySetResult(failure);
        }
    }

    private sealed class ThrowingObserver(Exception failure) : IWorkflowEventObserver
    {
        public void OnEvent(WorkflowEvent workflowEvent) => throw failure;
    }

    private sealed class CancellingObserver(CancellationTokenSource caller) : IWorkflowEventObserver
    {
        public void OnEvent(WorkflowEvent workflowEvent)
        {
            if (workflowEvent is ExecutorFailedEvent)
                caller.Cancel();
        }
    }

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
