using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Persistence.Tests;

public sealed class WorkflowExecutionTests
{
    [Fact]
    public async Task CheckpointFreeTurn_TimeoutSignalsNativeCancellationBeforeExecutorReturns()
    {
        var token = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var executor = new HeldExecutor();
        var graph = new WorkflowBuilder(executor).Build();
        var bound = TimeSpan.FromSeconds(10);
        var turn = NativeWorkflowExecution.StartWithoutCheckpointsAsync(
            graph,
            "input",
            cancellationToken: deadline.Token
        );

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

    [Fact]
    public async Task CheckpointFreeTurn_PropagatesNativeExecutorException()
    {
        var failure = new InvalidOperationException("native executor failure");
        var graph = new WorkflowBuilder(new LifecycleExecutor(failure)).Build();
        var observed = new List<WorkflowEvent>();

        var thrown = await Record.ExceptionAsync(() =>
            NativeWorkflowExecution.StartWithoutCheckpointsAsync(
                graph,
                "input",
                observed.Add,
                TestContext.Current.CancellationToken
            )
        );

        var nativeFailure = Assert.Single(observed.OfType<ExecutorFailedEvent>());
        Assert.Same(nativeFailure.Data, thrown);
        Assert.Same(failure, thrown!.GetBaseException());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckpointFreeTurn_PreservesExecutionFailureWhenRequestingCancellation(
        bool throwOnCancel
    )
    {
        var token = TestContext.Current.CancellationToken;
        var bound = TimeSpan.FromSeconds(10);
        var executor = new FailingCancellationExecutor(throwOnCancel);
        var observed = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var turn = NativeWorkflowExecution.StartWithoutCheckpointsAsync(
            new WorkflowBuilder(executor).Build(),
            "input",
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

    [Fact]
    public async Task CheckpointFreeTurn_ExecutionFailureSurvivesDisposalFailure()
    {
        var failure = new InvalidOperationException("native executor failure");
        var executor = new LifecycleExecutor(
            failure,
            new InvalidOperationException("cleanup failure")
        );
        var graph = new WorkflowBuilder(executor).Build();

        var thrown = await Record.ExceptionAsync(() =>
            NativeWorkflowExecution.StartWithoutCheckpointsAsync(
                graph,
                "input",
                cancellationToken: TestContext.Current.CancellationToken
            )
        );

        Assert.True(executor.Disposed);
        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task CheckpointFreeTurn_ReportsDisposalFailureAfterSuccessfulDrain()
    {
        var failure = new InvalidOperationException("cleanup failure");
        var executor = new LifecycleExecutor(null, failure);
        var graph = new WorkflowBuilder(executor).Build();

        var thrown = await Record.ExceptionAsync(() =>
            NativeWorkflowExecution.StartWithoutCheckpointsAsync(
                graph,
                "input",
                cancellationToken: TestContext.Current.CancellationToken
            )
        );

        Assert.True(executor.Disposed);
        Assert.Same(failure, thrown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckpointFreeTurn_ObservesCancellationThroughDisposal(
        bool cancelDuringDisposal
    )
    {
        var token = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var bound = TimeSpan.FromSeconds(10);
        var executor = new HeldDisposalExecutor();
        var turn = NativeWorkflowExecution.StartWithoutCheckpointsAsync(
            new WorkflowBuilder(executor).Build(),
            "input",
            cancellationToken: caller.Token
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

    private sealed class HeldDisposalExecutor()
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
