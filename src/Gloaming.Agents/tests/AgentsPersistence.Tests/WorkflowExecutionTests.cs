using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Persistence.Tests;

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
    public async Task Turn_TimeoutSignalsNativeCancellationBeforeExecutorReturns(string entry)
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
            Assert.False(turn.IsCompleted);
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
    public async Task Turn_PropagatesNativeExecutorException(string entry)
    {
        var failure = new InvalidOperationException("native executor failure");
        var observed = new List<WorkflowEvent>();

        var thrown = await Record.ExceptionAsync(() =>
            Turn(
                entry,
                new LifecycleExecutor(failure),
                () => new LifecycleExecutor(null),
                observed.Add,
                TestContext.Current.CancellationToken
            )
        );

        var nativeFailure = Assert.Single(observed.OfType<ExecutorFailedEvent>());
        Assert.Same(nativeFailure.Data, thrown);
        Assert.Same(failure, thrown!.GetBaseException());
    }

    [Theory]
    [MemberData(nameof(EntriesAndFlags))]
    public async Task Turn_PreservesExecutionFailureWhenRequestingCancellation(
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
            item =>
            {
                if (item is ExecutorFailedEvent { Data: Exception failure })
                    observed.TrySetResult(failure);
            },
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
        Assert.Same(original, completion);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task Turn_ExecutionFailureSurvivesDisposalFailure(string entry)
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
        Assert.Same(failure, thrown);
    }

    [Theory]
    [MemberData(nameof(Entries))]
    public async Task Turn_ReportsDisposalFailureAfterSuccessfulDrain(string entry)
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
    public async Task Turn_ObservesCancellationThroughDisposal(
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

    private static async Task<IReadOnlyList<WorkflowEvent>> Turn<TExecutor>(
        string entry,
        TExecutor executor,
        Func<TExecutor> inert,
        Action<WorkflowEvent>? observe,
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
                    observe,
                    cancellationToken
                );
            case "start":
                return await NativeWorkflowExecution.StartAsync(
                    new WorkflowBuilder(executor).Build(),
                    "input",
                    CheckpointManager.CreateInMemory(),
                    observe,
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
                    observe,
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
        private CancellationTokenRegistration registration;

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
            registration = cancellationToken.Register(() =>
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
            await registration.DisposeAsync();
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
