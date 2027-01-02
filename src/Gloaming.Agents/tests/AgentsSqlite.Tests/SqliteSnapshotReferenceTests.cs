using System.Text.Json;
using Gloaming.Agents.Behaviour;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Sqlite.Tests;

// Which snapshots are found in what MAF writes for a workflow inside another one. It depends on nothing
// the database does, so one suite is enough. SnapshotIdTests has the forms of the JSON.
public sealed class SqliteSnapshotReferenceTests(SqliteFixture sqlite)
    : PersistenceProof(new SqliteDatabase(sqlite))
{
    [Fact]
    public async Task Checkpoint_OfAWorkflowWithANestedOne_NamesTheSnapshotOfTheNestedAgent()
    {
        await using var database = Open(await DatabaseAsync());
        var outer = new WorkflowBuilder(
            DemoWorkflow.Build(History(database), new RecordingClient()).BindAsExecutor("inner")
        ).Build();

        var events = await NativeWorkflowExecution.StartAsync(
            outer,
            new DraftInput("text"),
            Checkpoints(database, Token),
            cancellationToken: Token
        );

        var last = events
            .OfType<SuperStepCompletedEvent>()
            .Select(x => x.CompletionInfo?.Checkpoint)
            .Last(x => x is not null)!;
        Assert.Equal(
            [await StoredSnapshotAsync(database)],
            AgentHistoryRetention.ReadSnapshotIds(await ReadAsync(database, last))
        );
    }

    // With a store of its own, the session refers to a checkpoint and names no snapshot, as the guide
    // warns. If a case fails after an update of MAF, its format has changed: check the guide.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Session_OfAWorkflowHostedAsAnAgent_NamesItsSnapshotOnlyWithoutAStoreOfItsOwn(
        bool ownStore
    )
    {
        await using var database = Open(await DatabaseAsync());
        var agent = Hosted(database, ownStore);
        var session = await agent.CreateSessionAsync(Token);
        await agent.RunAsync("text", session, cancellationToken: Token);
        string snapshot = await StoredSnapshotAsync(database);

        var serialized = await agent.SerializeSessionAsync(session, cancellationToken: Token);

        Assert.Equal(ownStore ? [] : [snapshot], AgentHistoryRetention.ReadSnapshotIds(serialized));
        if (!ownStore)
            return;

        // The way that the guide gives: the checkpoint has the snapshot.
        var restored = await agent.DeserializeSessionAsync(serialized, cancellationToken: Token);
#pragma warning disable MAAI001 // The guide names this experimental type, as the only public way.
        var current = restored.GetService<WorkflowSessionCheckpointRecovery>()?.CurrentCheckpoint;
#pragma warning restore MAAI001
        Assert.NotNull(current);
        Assert.Equal(
            [snapshot],
            AgentHistoryRetention.ReadSnapshotIds(await ReadAsync(database, current))
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checkpoint_OfAWorkflowWithAHostedOne_NamesItsSnapshotOnlyWithoutAStoreOfItsOwn(
        bool ownStore
    )
    {
        await using var database = Open(await DatabaseAsync());
        await using var run = await InProcessExecution
            .Default.WithCheckpointing(CheckpointManager.CreateJson(Checkpoints(database, Token)))
            .RunStreamingAsync(
                AgentWorkflowBuilder.BuildSequential(Hosted(database, ownStore)),
                new List<ChatMessage> { new(ChatRole.User, "text") },
                "outer",
                Token
            );
        Assert.True(await run.TrySendMessageAsync(new TurnToken(emitEvents: false)));
        CheckpointInfo? last = null;
        await foreach (var happened in run.WatchStreamAsync(Token))
            if (happened is SuperStepCompletedEvent { CompletionInfo.Checkpoint: { } checkpoint })
                last = checkpoint;

        Assert.NotNull(last);
        string snapshot = await StoredSnapshotAsync(database);
        Assert.Equal(
            ownStore ? [] : [snapshot],
            AgentHistoryRetention.ReadSnapshotIds(await ReadAsync(database, last))
        );
    }

    private static AIAgent Hosted(DemoContext database, bool ownStore) =>
        AgentWorkflowBuilder
            .BuildSequential(Agent(database, new RecordingClient()))
            .AsAIAgent(
                "hosted",
                "hosted",
                executionEnvironment: ownStore
                    ? InProcessExecution.Default.WithCheckpointing(
                        CheckpointManager.CreateJson(Checkpoints(database, Token))
                    )
                    : null
            );

    private static async Task<JsonElement> ReadAsync(
        DemoContext database,
        CheckpointInfo checkpoint
    ) =>
        await Checkpoints(database, Token)
            .RetrieveCheckpointAsync(checkpoint.SessionId, checkpoint);

    private static Task<string> StoredSnapshotAsync(DemoContext database) =>
        database.Set<AgentHistorySnapshot>().Select(x => x.Id).SingleAsync(Token);
}
