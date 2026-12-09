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
        var graph = new WorkflowBuilder(new FailingExecutor(failure)).Build();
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

    private sealed class FailingExecutor(Exception failure) : Executor<string>("failing")
    {
        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => throw failure;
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
