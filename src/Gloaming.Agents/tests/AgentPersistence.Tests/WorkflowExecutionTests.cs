using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI.Workflows;

namespace AgentPersistenceTests;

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
