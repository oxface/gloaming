using System.Text.Json;
using Gloaming.Agents.TestSupport;
using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace Gloaming.Agents.Tests;

public sealed class WorkflowInputTests
{
    public static TheoryData<string> Starts => ["checkpoint-free", "start"];

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_OfATypeTheWorkflowDoesNotAccept_IsRefusedBeforeAHandlerRuns(
        string start
    )
    {
        var executor = new HandlingExecutor<string>();
        var observed = new RecordedEvents();

        var refusal = await Assert.ThrowsAsync<ArgumentException>(() =>
            Start(start, executor, 1, observed)
        );

        Assert.Equal("input", refusal.ParamName);
        Assert.Contains(typeof(int).ToString(), refusal.Message, StringComparison.Ordinal);
        Assert.Contains(executor.Id, refusal.Message, StringComparison.Ordinal);
        Assert.Equal(0, executor.Handled);
        Assert.Empty(observed.Events);
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_OfAnAcceptedTypeDeclaredAsObject_IsRefused(string start)
    {
        var executor = new HandlingExecutor<string>();

        await Assert.ThrowsAsync<ArgumentException>(() => Start<object>(start, executor, "input"));

        Assert.Equal(0, executor.Handled);
    }

    [Fact]
    public async Task Checkpoint_OfARefusedInput_IsNotSaved()
    {
        var store = new CountingStore();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            NativeWorkflowExecution.StartAsync(
                new WorkflowBuilder(new HandlingExecutor<string>()).Build(),
                1,
                NativeWorkflowExecution.Checkpoints(store),
                cancellationToken: TestContext.Current.CancellationToken
            )
        );

        Assert.Equal(0, store.Created);
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_OfATypeDerivedFromAnAcceptedOne_StartsTheWorkflow(string start)
    {
        var executor = new HandlingExecutor<Request>();

        await Start(start, executor, new UrgentRequest());

        Assert.Equal(1, executor.Handled);
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task Input_ForAWorkflowThatAcceptsEveryType_StartsTheWorkflow(string start)
    {
        var executor = new CatchAllExecutor();

        await Start(start, executor, 1);

        Assert.Equal(1, executor.Handled);
    }

    private static Task<IReadOnlyList<WorkflowEvent>> Start<TInput>(
        string start,
        Executor executor,
        TInput input,
        IWorkflowEventObserver? observer = null
    )
        where TInput : notnull
    {
        var graph = new WorkflowBuilder(executor).Build();
        var token = TestContext.Current.CancellationToken;
        return start switch
        {
            "checkpoint-free" => NativeWorkflowExecution.StartWithoutCheckpointsAsync(
                graph,
                input,
                observer,
                token
            ),
            "start" => NativeWorkflowExecution.StartAsync(
                graph,
                input,
                CheckpointManager.CreateInMemory(),
                observer,
                token
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(start)),
        };
    }

    private class Request;

    private sealed class UrgentRequest : Request;

    private sealed class HandlingExecutor<TInput>() : Executor<TInput>("handling")
    {
        public int Handled { get; private set; }

        public override ValueTask HandleAsync(
            TInput input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            Handled++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CatchAllExecutor() : Executor("catch-all")
    {
        public int Handled { get; private set; }

        protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocolBuilder) =>
            protocolBuilder.ConfigureRoutes(routes =>
                routes.AddCatchAll(
                    (_, _, _) =>
                    {
                        Handled++;
                        return ValueTask.CompletedTask;
                    }
                )
            );
    }

    private sealed class CountingStore : JsonCheckpointStore
    {
        public int Created { get; private set; }

        public override ValueTask<CheckpointInfo> CreateCheckpointAsync(
            string sessionId,
            JsonElement value,
            CheckpointInfo? parent = null
        )
        {
            Created++;
            return ValueTask.FromResult(new CheckpointInfo(sessionId, Guid.NewGuid().ToString()));
        }

        public override ValueTask<JsonElement> RetrieveCheckpointAsync(
            string sessionId,
            CheckpointInfo key
        ) => throw new NotSupportedException();

        public override ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(
            string sessionId,
            CheckpointInfo? withParent = null
        ) => throw new NotSupportedException();
    }
}
