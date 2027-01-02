using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.AgentPersistenceDemo;

// One operation on the document. The caller owns the transaction, the lock and the save of the
// document's own row.
public sealed class DocumentEditor(
    DemoContext database,
    AgentHistory<DemoContext> history,
    AgentCheckpoints<DemoContext> checkpoints,
    ConversationTranscripts<DemoContext> transcripts,
    RecordingClient client
)
{
    private const string Conversation = "document";

    public async Task StartAsync(DraftInput input, CancellationToken cancellationToken)
    {
        var head = new DocumentHead();
        database.Add(head);
        var events = await NativeWorkflowExecution.StartAsync(
            DemoWorkflow.Build(OpenHistory(), client),
            input,
            OpenCheckpoints(cancellationToken),
            cancellationToken: cancellationToken
        );
        DemoWorkflow.Capture(head, events);
        await ShowProposalAsync(head, cancellationToken);
    }

    public async Task RefineAsync(string feedback, CancellationToken cancellationToken)
    {
        var head = await database.Set<DocumentHead>().SingleAsync(cancellationToken);
        var events = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
            DemoWorkflow.Build(OpenHistory(), client),
            new(head.SessionId, head.CheckpointId),
            OpenCheckpoints(cancellationToken),
            head.RequestId,
            new(false, feedback),
            cancellationToken: cancellationToken
        );
        DemoWorkflow.Capture(head, events);
        await ShowProposalAsync(head, cancellationToken);
    }

    public async Task AcceptAsync(CancellationToken cancellationToken)
    {
        var head = await database.Set<DocumentHead>().SingleAsync(cancellationToken);
        var events = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
            DemoWorkflow.Build(OpenHistory(), client),
            new(head.SessionId, head.CheckpointId),
            OpenCheckpoints(cancellationToken),
            head.RequestId,
            new(true),
            cancellationToken: cancellationToken
        );
        head.Accepted = events.Output<string>()
            ?? throw new InvalidOperationException("The turn accepted no document.");
    }

    // Deletes what no later step can resume or read. The caller holds the document's lock.
    public async Task RemoveOldStateAsync(
        DateTimeOffset recordedBefore,
        CancellationToken cancellationToken
    )
    {
        var head = await database.Set<DocumentHead>().SingleAsync(cancellationToken);
        var current = new CheckpointInfo(head.SessionId, head.CheckpointId);
        // The checkpoint holds the agent's session, which refers to one snapshot of the history.
        var state = await OpenCheckpoints(cancellationToken)
            .RetrieveCheckpointAsync(current.SessionId, current);
        await AgentCheckpointRetention.DeleteBatchAsync(
            database,
            database.Partition,
            Conversation,
            [current],
            keepNewest: 1,
            recordedBefore,
            batchSize: 100,
            cancellationToken
        );
        await AgentHistoryRetention.DeleteBatchAsync(
            database,
            database.Partition,
            Conversation,
            AgentHistoryRetention.ReadSnapshotIds(state),
            keepNewest: 1,
            recordedBefore,
            batchSize: 100,
            cancellationToken
        );
    }

    public async Task<int> CountProposalsAsync(CancellationToken cancellationToken) =>
        (
            await transcripts
                .Open(database.Partition, Conversation)
                .ReadAsync(cancellationToken: cancellationToken)
        ).Count;

    private EfChatHistoryProvider<DemoContext> OpenHistory() =>
        history.Open(database.Partition, Conversation, "editor");

    private EfCheckpointStore<DemoContext> OpenCheckpoints(CancellationToken cancellationToken) =>
        checkpoints.Open(database.Partition, Conversation, cancellationToken: cancellationToken);

    private async Task ShowProposalAsync(DocumentHead head, CancellationToken cancellationToken) =>
        await transcripts
            .Open(database.Partition, Conversation)
            .AppendAsync(
                Guid.NewGuid(),
                "proposal",
                2,
                JsonSerializer.SerializeToElement(new { text = head.Proposal }),
                DateTimeOffset.UtcNow,
                cancellationToken
            );
}
