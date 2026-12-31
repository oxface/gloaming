using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI.Workflows;

namespace Gloaming.Agents.Tests;

// Runs real turns, because the checkpoint that holds a request follows from the order of MAF's
// events. Each graph is built anew for a resume.
public sealed class PendingRequestTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Request_AfterSeveralSupersteps_IsReturnedWithItsDataAndResumes()
    {
        await AssertResumesAsync(Graph);

        static Workflow Graph()
        {
            var first = new Relay("first");
            var second = new Relay("second");
            var ask = new Ask(new Question("publish?"));
            var port = Questions();
            var answer = new Answer();
            return new WorkflowBuilder(first)
                .AddEdge(first, second)
                .AddEdge(second, ask)
                .AddEdge(ask, port)
                .AddEdge(port, answer)
                .WithOutputFrom(answer)
                .Build();
        }
    }

    [Fact]
    public async Task Request_WhileAnotherBranchRunsOn_IsReturnedWithTheLastCheckpointAndResumes()
    {
        var events = await AssertResumesAsync(() => Branching(new Relay("last")));

        // Otherwise the case would not differ from the one above.
        Assert.True(CompletedAfterTheRequest(events).Length > 1);
    }

    [Fact]
    public async Task Request_FromASubWorkflow_IsReturnedWithACheckpointOfTheOuterWorkflowAndResumes()
    {
        await AssertResumesAsync(() =>
        {
            var inner = SubWorkflow();
            var outer = Questions();
            var start = new Relay("start");
            return new WorkflowBuilder(start)
                .AddEdge(start, inner)
                .AddEdge(inner, outer)
                .AddEdge(outer, inner)
                .WithOutputFrom(inner)
                .Build();
        });
    }

    // The request waits inside the sub-workflow, and the outer workflow raises none.
    [Fact]
    public async Task Request_FromASubWorkflowWithoutAPortInTheOuterWorkflow_IsNullAlthoughOneIsPending()
    {
        var inner = SubWorkflow();
        var start = new Relay("start");
        var events = await StartAsync(
            new WorkflowBuilder(start).AddEdge(start, inner).WithOutputFrom(inner).Build()
        );

        Assert.Null(events.PendingRequest<Question>());
        Assert.True(
            events.OfType<SuperStepCompletedEvent>().Last().CompletionInfo?.HasPendingRequests
        );
    }

    [Fact]
    public async Task Request_InATurnThatRaisedNone_IsNull()
    {
        var events = await NativeWorkflowExecution.StartAsync(
            new WorkflowBuilder(new Relay("only")).Build(),
            "input",
            CheckpointManager.CreateInMemory(),
            cancellationToken: Token
        );

        Assert.Null(events.PendingRequest<Question>());
    }

    // The type that the port declares decides, as in a resume. The data alone would match both.
    [Fact]
    public async Task Request_OfAnotherDeclaredType_IsNull()
    {
        var events = await StartAsync(Ports(new DetailedQuestion("publish?", "now")));

        Assert.NotNull(events.PendingRequest<Question>());
        Assert.Null(events.PendingRequest<DetailedQuestion>());
        Assert.Null(events.PendingRequest<Approval>());
    }

    [Fact]
    public async Task Requests_OfTwoTypes_AreEachReturnedForTheirOwnType()
    {
        var events = await StartAsync(Ports(new Question("publish?"), new Approval(3)));

        var question = events.PendingRequest<Question>();
        var approval = events.PendingRequest<Approval>();

        Assert.NotNull(question);
        Assert.NotNull(approval);
        Assert.Equal("publish?", question.Data.Text);
        Assert.Equal(3, approval.Data.Level);
        Assert.NotEqual(question.RequestId, approval.RequestId);
        Assert.Equal(question.Checkpoint, approval.Checkpoint);
    }

    [Fact]
    public async Task Requests_SeveralOfOneType_AreRefusedWithTheirNumber()
    {
        var events = await StartAsync(Ports(new Question("publish?"), new Question("archive?")));

        var refused = Assert.Throws<InvalidOperationException>(() =>
            events.PendingRequest<Question>()
        );

        Assert.Contains("2", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Request_InATurnWithoutCheckpoints_IsRefused()
    {
        var events = await NativeWorkflowExecution.StartWithoutCheckpointsAsync(
            Ports(new Question("publish?")),
            "input",
            cancellationToken: Token
        );

        Assert.Single(events.OfType<RequestInfoEvent>());
        Assert.Throws<InvalidOperationException>(() => events.PendingRequest<Question>());
        Assert.Null(events.PendingRequest<Approval>());
    }

    // The last completed superstep has a checkpoint here, but the one before the request: the
    // resume from it finds no request.
    [Fact]
    public async Task Request_WhenAnExecutorHaltsInItsSuperstep_IsRefusedInsteadOfGivenAnEarlierCheckpoint()
    {
        var checkpoints = CheckpointManager.CreateInMemory();
        var events = await NativeWorkflowExecution.StartAsync(
            Graph(),
            "input",
            checkpoints,
            cancellationToken: Token
        );
        var request = Assert.Single(events.OfType<RequestInfoEvent>()).Request;
        var earlier = events.OfType<SuperStepCompletedEvent>().Last().CompletionInfo?.Checkpoint;
        Assert.NotNull(earlier);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeWorkflowExecution.ResumeAsync<Question, string>(
                Graph(),
                earlier,
                checkpoints,
                request.RequestId,
                "yes",
                cancellationToken: Token
            )
        );

        Assert.Throws<InvalidOperationException>(() => events.PendingRequest<Question>());

        // The port raises the request in the superstep in which the other branch halts.
        static Workflow Graph()
        {
            var start = new Relay("start");
            var ask = new Ask(new Question("publish?"));
            var port = Questions();
            var answer = new Answer();
            var before = new Relay("before");
            var halt = new Halt();
            return new WorkflowBuilder(start)
                .AddEdge(start, ask)
                .AddEdge(ask, port)
                .AddEdge(port, answer)
                .AddEdge(start, before)
                .AddEdge(before, halt)
                .WithOutputFrom(answer)
                .Build();
        }
    }

    // The checkpoints after the request hold it, but they are not where the turn ended.
    [Fact]
    public async Task Request_WhenAnExecutorHaltsInALaterSuperstep_IsRefusedAlthoughEarlierCheckpointsHoldIt()
    {
        var checkpoints = CheckpointManager.CreateInMemory();
        var events = await NativeWorkflowExecution.StartAsync(
            Branching(new Halt()),
            "input",
            checkpoints,
            cancellationToken: Token
        );
        var request = Assert.Single(events.OfType<RequestInfoEvent>()).Request;
        var completed = CompletedAfterTheRequest(events);
        Assert.Equal(2, completed.Length);
        foreach (var superstep in completed)
        {
            var checkpoint = superstep.CompletionInfo?.Checkpoint;
            Assert.NotNull(checkpoint);
            // Does not throw, so the request is pending there.
            await NativeWorkflowExecution.ResumeAsync<Question, string>(
                Branching(new Halt()),
                checkpoint,
                checkpoints,
                request.RequestId,
                "yes",
                cancellationToken: Token
            );
        }

        Assert.Throws<InvalidOperationException>(() => events.PendingRequest<Question>());
    }

    [Fact]
    public async Task Request_LeftPendingByAResume_IsNotInItsEventsButStillPendingAtItsCheckpoint()
    {
        var checkpoints = CheckpointManager.CreateInMemory();
        var started = await NativeWorkflowExecution.StartAsync(
            Graph(),
            "input",
            checkpoints,
            cancellationToken: Token
        );
        var question = started.PendingRequest<Question>();
        var approval = started.PendingRequest<Approval>();
        Assert.NotNull(question);
        Assert.NotNull(approval);

        var resumed = await NativeWorkflowExecution.ResumeAsync<Question, string>(
            Graph(),
            question.Checkpoint,
            checkpoints,
            question.RequestId,
            "yes",
            cancellationToken: Token
        );

        Assert.Null(resumed.PendingRequest<Question>());
        Assert.Null(resumed.PendingRequest<Approval>());
        var last = Assert.IsType<SuperStepCompletedEvent>(resumed.OfType<SuperStepEvent>().Last());
        Assert.True(last.CompletionInfo?.HasPendingRequests);
        var newest = last.CompletionInfo?.Checkpoint;
        Assert.NotNull(newest);
        var finished = await NativeWorkflowExecution.ResumeAsync<Approval, string>(
            Graph(),
            newest,
            checkpoints,
            approval.RequestId,
            "granted",
            cancellationToken: Token
        );
        Assert.Equal("granted", finished.Output<string>());

        static Workflow Graph() => Ports(new Question("publish?"), new Approval(3));
    }

    [Fact]
    public void Text_OfAPendingRequest_NamesItsIdsWithoutItsData()
    {
        var text = new PendingWorkflowRequest<Question>(
            "request-1",
            new("session-1", "checkpoint-1"),
            new("secret")
        ).ToString();

        Assert.Contains("request-1", text, StringComparison.Ordinal);
        Assert.Contains("session-1", text, StringComparison.Ordinal);
        Assert.Contains("checkpoint-1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<WorkflowEvent>> AssertResumesAsync(Func<Workflow> graph)
    {
        var checkpoints = CheckpointManager.CreateInMemory();
        var events = await NativeWorkflowExecution.StartAsync(
            graph(),
            "input",
            checkpoints,
            cancellationToken: Token
        );

        var pending = events.PendingRequest<Question>();

        Assert.NotNull(pending);
        Assert.Equal("publish?", pending.Data.Text);
        // A resume can also work from an earlier checkpoint, so it does not show which one this is.
        Assert.Equal(
            events.OfType<SuperStepCompletedEvent>().Last().CompletionInfo?.Checkpoint,
            pending.Checkpoint
        );
        var resumed = await NativeWorkflowExecution.ResumeAsync<Question, string>(
            graph(),
            pending.Checkpoint,
            checkpoints,
            pending.RequestId,
            "yes",
            cancellationToken: Token
        );
        Assert.Equal("yes", resumed.Output<string>());
        return events;
    }

    private static Task<IReadOnlyList<WorkflowEvent>> StartAsync(Workflow graph) =>
        NativeWorkflowExecution.StartAsync(
            graph,
            "input",
            CheckpointManager.CreateInMemory(),
            cancellationToken: Token
        );

    private static SuperStepCompletedEvent[] CompletedAfterTheRequest(
        IReadOnlyList<WorkflowEvent> events
    ) => [.. events.SkipWhile(x => x is not RequestInfoEvent).OfType<SuperStepCompletedEvent>()];

    // One branch raises the request in the third superstep, the other reaches last in the fifth.
    private static Workflow Branching(Executor<string> last)
    {
        var start = new Relay("start");
        var ask = new Ask(new Question("publish?"));
        var port = Questions();
        var answer = new Answer();
        var first = new Relay("first");
        var second = new Relay("second");
        var third = new Relay("third");
        return new WorkflowBuilder(start)
            .AddEdge(start, ask)
            .AddEdge(ask, port)
            .AddEdge(port, answer)
            .AddEdge(start, first)
            .AddEdge(first, second)
            .AddEdge(second, third)
            .AddEdge(third, last)
            .WithOutputFrom(answer)
            .Build();
    }

    private static ExecutorBinding SubWorkflow()
    {
        var ask = new Ask(new Question("publish?"));
        var port = Questions();
        var answer = new Answer();
        return new WorkflowBuilder(ask)
            .AddEdge(ask, port)
            .AddEdge(port, answer)
            .WithOutputFrom(answer)
            .Build()
            .BindAsExecutor("inner");
    }

    // Sends each request to the port of its type, and each answer to one output.
    private static Workflow Ports(params object[] requests)
    {
        var ask = new Ask(requests);
        var questions = Questions();
        var approvals = RequestPort.Create<Approval, string>("approvals");
        var answer = new Answer();
        return new WorkflowBuilder(ask)
            .AddEdge(ask, questions)
            .AddEdge(ask, approvals)
            .AddEdge(questions, answer)
            .AddEdge(approvals, answer)
            .WithOutputFrom(answer)
            .Build();
    }

    private static RequestPort<Question, string> Questions() =>
        RequestPort.Create<Question, string>("questions");

    private record Question(string Text);

    private sealed record DetailedQuestion(string Text, string Detail) : Question(Text);

    private sealed record Approval(int Level);

    [SendsMessage(typeof(string))]
    private sealed class Relay(string id) : Executor<string>(id)
    {
        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => context.SendMessageAsync(input, cancellationToken: cancellationToken);
    }

    [SendsMessage(typeof(Question))]
    [SendsMessage(typeof(Approval))]
    private sealed class Ask(params object[] requests) : Executor<string>("ask")
    {
        public override async ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            foreach (var request in requests)
                await context.SendMessageAsync(request, cancellationToken: cancellationToken);
        }
    }

    private sealed class Halt() : Executor<string>("halt")
    {
        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => context.RequestHaltAsync();
    }

    [YieldsOutput(typeof(string))]
    private sealed class Answer() : Executor<string>("answer")
    {
        public override ValueTask HandleAsync(
            string response,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => context.YieldOutputAsync(response, cancellationToken);
    }
}
