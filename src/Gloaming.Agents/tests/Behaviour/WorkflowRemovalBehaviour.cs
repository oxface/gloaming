using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Behaviour;

// A workflow that waits for a person while its conversation's old rows are removed. Two later turns
// ran to their end and the application lost their outcome, so the checkpoint that waits and its
// snapshot are not among the newest.
public abstract class WorkflowRemovalBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    [Fact]
    public async Task WaitingRequest_NamedInBothRemovals_IsAnsweredWithItsHistory()
    {
        var (connection, client, waiting) = await WaitingAsync();
        await using var database = Open(connection);
        var state = await Checkpoints(database, Token)
            .RetrieveCheckpointAsync(waiting.Checkpoint.SessionId, waiting.Checkpoint);
        var snapshots = AgentHistoryRetention.ReadSnapshotIds(state);
        Assert.Single(snapshots);

        await RemoveAsync(database, [waiting.Checkpoint], snapshots);

        // The newest one and the named one.
        Assert.Equal(2, await CountAsync(database, "checkpoint"));
        Assert.Equal(2, await CountAsync(database, "history"));
        var answered = await AnswerAsync(database, client, waiting);
        Assert.Equal("Draft: answer", answered.PendingRequest<ReviewRequest>()?.Data.Proposal);
        Assert.Contains("original-marker", client.Inputs[^1], StringComparison.Ordinal);
        Assert.DoesNotContain("lost-marker", client.Inputs[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaitingRequest_WithItsCheckpointRemoved_IsRefusedBeforeTheWorkflowRuns()
    {
        var (connection, client, waiting) = await WaitingAsync();
        await using var database = Open(connection);
        await RemoveAsync(database, [], []);
        int calls = client.Inputs.Count;

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            AnswerAsync(database, client, waiting)
        );

        Assert.Equal(calls, client.Inputs.Count);
        Assert.Equal(1, await CountAsync(database, "checkpoint"));
    }

    [Fact]
    public async Task WaitingRequest_WithOnlyItsSnapshotRemoved_FailsTheTurnBeforeTheModelIsCalled()
    {
        var (connection, client, waiting) = await WaitingAsync();
        await using var database = Open(connection);
        await RemoveAsync(database, [waiting.Checkpoint], []);
        int calls = client.Inputs.Count;

        var failed = await Assert.ThrowsAsync<WorkflowTurnFailedException>(() =>
            AnswerAsync(database, client, waiting)
        );

        Assert.IsType<InvalidOperationException>(failed.GetBaseException());
        Assert.Equal(calls, client.Inputs.Count);
    }

    private async Task<(
        string Connection,
        RecordingClient Client,
        PendingWorkflowRequest<ReviewRequest> Waiting
    )> WaitingAsync()
    {
        var connection = await DatabaseAsync();
        var client = new RecordingClient();
        await using var database = Open(connection);
        var started = await NativeWorkflowExecution.StartAsync(
            DemoWorkflow.Build(History(database), client),
            new DraftInput("original-marker"),
            Checkpoints(database, Token),
            cancellationToken: Token
        );
        var waiting = started.PendingRequest<ReviewRequest>();
        Assert.NotNull(waiting);
        for (int i = 0; i < 2; i++)
            await AnswerAsync(database, client, waiting, "lost-marker");

        Assert.Equal(3, await CountAsync(database, "history"));
        return (connection, client, waiting);
    }

    private static Task<IReadOnlyList<WorkflowEvent>> AnswerAsync(
        DemoContext database,
        RecordingClient client,
        PendingWorkflowRequest<ReviewRequest> waiting,
        string feedback = "answer"
    ) =>
        NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
            DemoWorkflow.Build(History(database), client),
            waiting.Checkpoint,
            Checkpoints(database, Token),
            waiting.RequestId,
            new(false, feedback),
            cancellationToken: Token
        );

    private static async Task RemoveAsync(
        DemoContext database,
        CheckpointInfo[] checkpoints,
        IReadOnlyList<string> snapshots
    )
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(1);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.NotEqual(
            0,
            await AgentCheckpointRetention.DeleteBatchAsync(
                database,
                "demo",
                "document",
                checkpoints,
                1,
                cutoff,
                1000,
                Token
            )
        );
        Assert.NotEqual(
            0,
            await AgentHistoryRetention.DeleteBatchAsync(
                database,
                "demo",
                "document",
                snapshots,
                1,
                cutoff,
                1000,
                Token
            )
        );
        await transaction.CommitAsync(Token);
    }
}
