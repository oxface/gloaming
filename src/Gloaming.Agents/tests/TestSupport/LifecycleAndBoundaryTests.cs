using System.Text.Json;
using AgentPersistenceDemo;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using DemoProgram = AgentPersistenceDemo.AdoptionJourney;

namespace Gloaming.Agents.TestSupport;

public abstract partial class PersistenceTests
{
    [Fact]
    public async Task TranscriptAppend_WithoutATransaction_IsRejectedAndStoresNoEntry()
    {
        await using var database = Open(await DatabaseAsync());
        var payload = JsonSerializer.SerializeToElement("value");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DemoProgram
                .Transcript(database)
                .AppendAsync(Guid.NewGuid(), "message", 1, payload, DateTimeOffset.UtcNow, Token)
        );
        Assert.Empty(await database.Set<ConversationEntry>().ToArrayAsync(Token));
    }

    [Fact]
    public async Task AgentStoreWrites_WithoutATransactionOnADedicatedContext_AreCommitted()
    {
        var connection = await DatabaseAsync();
        var payload = JsonSerializer.SerializeToElement(new { state = "checkpointed" });
        var agent = new ChatClientAgent(new RecordingClient());
        var session = await agent.CreateSessionAsync(Token);
        CheckpointInfo checkpoint;
        await using (var stores = Open(connection))
        {
            var checkpoints = new EfCheckpointStore<DemoContext>(
                stores,
                stores.Contexts,
                "demo",
                "document",
                cancellationToken: Token
            );
            checkpoint = await checkpoints.CreateCheckpointAsync("session", payload);
            // The parent check and the next sequence read the first checkpoint back at once.
            await checkpoints.CreateCheckpointAsync("session", payload, checkpoint);
#pragma warning disable MAAI001 // Native successful-invocation hook stores one snapshot directly.
            await new EfChatHistoryProvider<DemoContext>(
                stores,
                stores.Contexts,
                "demo",
                "document",
                "editor"
            ).InvokedAsync(
                new(
                    agent,
                    session,
                    [new(ChatRole.User, "request")],
                    [new(ChatRole.Assistant, "response")]
                ),
                Token
            );
#pragma warning restore MAAI001
            Assert.Null(stores.Database.CurrentTransaction);
        }

        await using var fresh = Open(connection);
        var restored = await new EfCheckpointStore<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        ).RetrieveCheckpointAsync("session", checkpoint);
        Assert.Equal(payload.GetRawText(), restored.GetRawText());
#pragma warning disable MAAI001 // Native loading hook restores the committed snapshot.
        var messages = await new EfChatHistoryProvider<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            "editor"
        ).InvokingAsync(new(agent, session, []), Token);
#pragma warning restore MAAI001
        Assert.Equal(["request", "response"], messages.Select(x => x.Text));
    }

    [Fact]
    public async Task PendingRequest_AmongSeveral_IsAnsweredAloneAndOnlyAsItsOwnType()
    {
        var connection = await DatabaseAsync();
        string rightId;
        CheckpointInfo checkpoint;
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var events = await NativeWorkflowExecution.StartAsync(
                MultiRequestGraph(),
                new DraftInput("typed-input"),
                DemoProgram.Manager(database, Token),
                cancellationToken: Token
            );
            Assert.Equal(2, events.OfType<RequestInfoEvent>().Count());
            var left = events
                .OfType<RequestInfoEvent>()
                .Single(x => x.Request.IsDataOfType<LeftRequest>())
                .Request;
            rightId = events
                .OfType<RequestInfoEvent>()
                .Single(x => x.Request.IsDataOfType<RightRequest>())
                .Request.RequestId;
            checkpoint = events
                .OfType<SuperStepCompletedEvent>()
                .Last()
                .CompletionInfo!.Checkpoint!;
            var resumed = await NativeWorkflowExecution.ResumeAsync<LeftRequest, ReviewResponse>(
                MultiRequestGraph(),
                checkpoint,
                DemoProgram.Manager(database, Token),
                left.RequestId,
                new(true, "left-only"),
                cancellationToken: Token
            );
            Assert.Contains(resumed.OfType<WorkflowOutputEvent>(), x =>
                Equals(x.Data, "left:left-only")
            );
            Assert.DoesNotContain(resumed.OfType<WorkflowOutputEvent>(), x =>
                x.Data?.ToString()?.StartsWith("right:", StringComparison.Ordinal) == true
            );
            checkpoint = resumed
                .OfType<SuperStepCompletedEvent>()
                .Last()
                .CompletionInfo!.Checkpoint!;
            await transaction.CommitAsync(Token);
        }

        await using var fresh = Open(connection);
        await using var next = await fresh.Database.BeginTransactionAsync(Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeWorkflowExecution.ResumeAsync<LeftRequest, ReviewResponse>(
                MultiRequestGraph(),
                checkpoint,
                DemoProgram.Manager(fresh, Token),
                rightId,
                new(true),
                cancellationToken: Token
            )
        );
        var observed = new RecordedEvents();
        var result = await NativeWorkflowExecution.ResumeAsync<RightRequest, ReviewResponse>(
            MultiRequestGraph(),
            checkpoint,
            DemoProgram.Manager(fresh, Token),
            rightId,
            new(true, "right-only"),
            observed,
            Token
        );
        Assert.Contains(observed.Events.OfType<RequestInfoEvent>(), x =>
            x.Request.RequestId == rightId
        );
        Assert.Contains(result.OfType<WorkflowOutputEvent>(), x =>
            Equals(x.Data, "right:right-only")
        );
        await next.CommitAsync(Token);
    }

    [Fact]
    public async Task FailedOrCancelledTurn_RolledBackByTheCaller_SurfacesItsExceptionAndLeavesNoRows()
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var failure = new InvalidOperationException("deterministic-provider-failure");
            var client = new RecordingClient { BeforeResponse = _ => throw failure };
            var observed = new RecordedEvents();
            var thrown = await Assert.ThrowsAsync<WorkflowTurnFailedException>(() =>
                NativeWorkflowExecution.StartAsync(
                    DemoWorkflow.Build(database, client),
                    new DraftInput("failure"),
                    DemoProgram.Manager(database, Token),
                    observed,
                    Token
                )
            );
            Assert.Same(failure, thrown.GetBaseException());
            Assert.Same(
                observed
                    .Events.Select(x =>
                        x switch
                        {
                            ExecutorFailedEvent failed => failed.Data,
                            WorkflowErrorEvent error => error.Exception,
                            _ => null,
                        }
                    )
                    .First(x => x is not null),
                thrown.InnerException
            );
            await transaction.RollbackAsync(Token);
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var client = new RecordingClient
            {
                BeforeResponse = async token =>
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                },
            };
            var run = NativeWorkflowExecution.StartAsync(
                DemoWorkflow.Build(database, client),
                new DraftInput("cancel"),
                DemoProgram.Manager(database, cancellation.Token),
                cancellationToken: cancellation.Token
            );
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await run.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            await transaction.RollbackAsync(Token);
        }

        await using var fresh = Open(connection);
        Assert.Empty(await fresh.Set<AgentHistorySnapshot>().ToArrayAsync(Token));
        Assert.Empty(await fresh.Set<AgentCheckpoint>().ToArrayAsync(Token));
    }

    private sealed record LeftRequest(string Text);

    private sealed record RightRequest(string Text);

    private static Workflow MultiRequestGraph()
    {
        var start = new Fork();
        var left = RequestPort.Create<LeftRequest, ReviewResponse>("left-port");
        var right = RequestPort.Create<RightRequest, ReviewResponse>("right-port");
        var leftOutput = new Answer("left");
        var rightOutput = new Answer("right");
        return new WorkflowBuilder(start)
            .WithName("two-pending-ports")
            .AddEdge(start, left)
            .AddEdge(start, right)
            .AddEdge(left, leftOutput)
            .AddEdge(right, rightOutput)
            .WithOutputFrom(leftOutput, rightOutput)
            .Build();
    }

    [SendsMessage(typeof(LeftRequest))]
    [SendsMessage(typeof(RightRequest))]
    private sealed class Fork() : Executor<DraftInput>("fork")
    {
        public override async ValueTask HandleAsync(
            DraftInput input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            await context.SendMessageAsync(
                new LeftRequest(input.Text),
                cancellationToken: cancellationToken
            );
            await context.SendMessageAsync(
                new RightRequest(input.Text),
                cancellationToken: cancellationToken
            );
        }
    }

    [YieldsOutput(typeof(string))]
    private sealed class Answer : Executor<ReviewResponse>
    {
        private readonly string label;

        public Answer(string label)
            : base(label) => this.label = label;

        public override ValueTask HandleAsync(
            ReviewResponse response,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => context.YieldOutputAsync(label + ":" + response.Feedback, cancellationToken);
    }
}
