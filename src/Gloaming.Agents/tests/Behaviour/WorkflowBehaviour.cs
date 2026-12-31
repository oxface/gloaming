using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.TestSupport;
using Gloaming.Agents.Workflows;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using DemoProgram = Gloaming.Samples.AgentPersistenceDemo.AdoptionJourney;

namespace Gloaming.Agents.Behaviour;

// Native workflow turns whose checkpoints are read back from the database.
public abstract class WorkflowBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    [Fact]
    public async Task Branch_FromAnEarlierCheckpoint_ExcludesLaterContext()
    {
        var connection = await DatabaseAsync();
        var client = new RecordingClient();
        CheckpointInfo earlier;
        string earlierRequest;
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var head = new DocumentHead();
            database.Add(head);
            var events = await NativeWorkflowExecution.StartAsync(
                DemoWorkflow.Build(database, client),
                new DraftInput("original-workflow-marker"),
                DemoProgram.Checkpoints(database, Token),
                cancellationToken: Token
            );
            DemoWorkflow.Capture(head, events);
            earlier = new(head.SessionId, head.CheckpointId);
            earlierRequest = head.RequestId;
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var head = await database.Set<DocumentHead>().SingleAsync(Token);
            var events = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
                DemoWorkflow.Build(database, client),
                earlier,
                DemoProgram.Checkpoints(database, Token),
                earlierRequest,
                new(false, "later-workflow-marker"),
                cancellationToken: Token
            );
            DemoWorkflow.Capture(head, events);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }

        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var head = await database.Set<DocumentHead>().SingleAsync(Token);
            var events = await NativeWorkflowExecution.ResumeAsync<ReviewRequest, ReviewResponse>(
                DemoWorkflow.Build(database, client),
                earlier,
                DemoProgram.Checkpoints(database, Token),
                earlierRequest,
                new(false, "independent-branch"),
                cancellationToken: Token
            );
            DemoWorkflow.Capture(head, events);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
            Assert.Contains(
                "original-workflow-marker",
                client.Inputs[^1],
                StringComparison.Ordinal
            );
            Assert.DoesNotContain(
                "later-workflow-marker",
                client.Inputs[^1],
                StringComparison.Ordinal
            );
            Assert.Equal(3, await database.Set<AgentHistorySnapshot>().CountAsync(Token));
        }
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
                DemoProgram.Checkpoints(database, Token),
                cancellationToken: Token
            );
            var left = events.PendingRequest<LeftRequest>();
            var right = events.PendingRequest<RightRequest>();
            Assert.NotNull(left);
            Assert.NotNull(right);
            rightId = right.RequestId;
            var resumed = await NativeWorkflowExecution.ResumeAsync<LeftRequest, ReviewResponse>(
                MultiRequestGraph(),
                left.Checkpoint,
                DemoProgram.Checkpoints(database, Token),
                left.RequestId,
                new(true, "left-only"),
                cancellationToken: Token
            );
            Assert.Equal("left:left-only", resumed.Output<string>());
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
                DemoProgram.Checkpoints(fresh, Token),
                rightId,
                new(true),
                cancellationToken: Token
            )
        );
        var observed = new RecordedEvents();
        var result = await NativeWorkflowExecution.ResumeAsync<RightRequest, ReviewResponse>(
            MultiRequestGraph(),
            checkpoint,
            DemoProgram.Checkpoints(fresh, Token),
            rightId,
            new(true, "right-only"),
            observed,
            cancellationToken: Token
        );
        Assert.Contains(observed.Events.OfType<RequestInfoEvent>(), x =>
            x.Request.RequestId == rightId
        );
        Assert.Equal("right:right-only", result.Output<string>());
        await next.CommitAsync(Token);
    }

    // How a turn fails or is cancelled is proven without a database in Agents.Tests. Here only the
    // rows: the checkpoints a failed turn wrote belong to the caller's transaction.
    [Fact]
    public async Task FailedTurn_RolledBackByTheCaller_LeavesNoRows()
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var client = new RecordingClient
            {
                BeforeResponse = _ => throw new InvalidOperationException("provider failure"),
            };
            await Assert.ThrowsAsync<WorkflowTurnFailedException>(() =>
                NativeWorkflowExecution.StartAsync(
                    DemoWorkflow.Build(database, client),
                    new DraftInput("failure"),
                    DemoProgram.Checkpoints(database, Token),
                    cancellationToken: Token
                )
            );
            // The superstep before the failing one was checkpointed.
            Assert.NotEmpty(await database.Set<AgentCheckpoint>().ToArrayAsync(Token));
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
        private readonly string _label;

        public Answer(string label)
            : base(label) => _label = label;

        public override ValueTask HandleAsync(
            ReviewResponse response,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => context.YieldOutputAsync(_label + ":" + response.Feedback, cancellationToken);
    }
}
