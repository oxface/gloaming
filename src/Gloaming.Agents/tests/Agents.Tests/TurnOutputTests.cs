using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Tests;

public sealed class TurnOutputTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Output_OnlyOneOfItsType_IsReturned()
    {
        var events = await YieldAsync(new Outcome("done"), 3);

        Assert.Equal(new Outcome("done"), events.Output<Outcome>());
    }

    [Fact]
    public async Task Output_InATurnThatYieldedNone_IsNull()
    {
        var events = await YieldAsync();

        Assert.Null(events.Output<Outcome>());
        Assert.Null(events.Output<int>());
    }

    [Fact]
    public async Task Output_InATurnThatYieldedOnlyAnotherType_IsNull()
    {
        var events = await YieldAsync("done");

        Assert.Single(events.OfType<WorkflowOutputEvent>());
        Assert.Null(events.Output<Outcome>());
        Assert.Null(events.Output<int>());
    }

    [Fact]
    public async Task Outputs_SeveralOfOneType_AreRefusedWithTheirNumber()
    {
        var events = await YieldAsync(new Outcome("first"), new Outcome("second"), 3, 4);

        var outcomes = Assert.Throws<InvalidOperationException>(() => events.Output<Outcome>());
        var numbers = Assert.Throws<InvalidOperationException>(() => events.Output<int>());

        Assert.Contains("2", outcomes.Message, StringComparison.Ordinal);
        Assert.Contains("2", numbers.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Output_OfAValueTypeWithItsDefaultValue_DiffersFromNoOutput()
    {
        var events = await YieldAsync(0);

        int? output = events.Output<int>();

        Assert.True(output.HasValue);
        Assert.Equal(0, output.Value);
    }

    // The response of an agent is a WorkflowOutputEvent too.
    [Fact]
    public async Task Output_BesideAnAgentResponse_IsChosenByTheTypeOfItsData()
    {
        var agent = new AIAgentBinding(
            new ChatClientAgent(
                new ScriptedClient(),
                new ChatClientAgentOptions { Id = "editor", Name = "Editor" }
            ),
            new AIAgentHostOptions
            {
                ForwardIncomingMessages = false,
                EmitAgentUpdateEvents = false,
                EmitAgentResponseEvents = true,
            }
        );
        var prepare = new Prepare();
        var finish = new Finish();
        var events = await NativeWorkflowExecution.StartWithoutCheckpointsAsync(
            new WorkflowBuilder(prepare)
                .AddEdge(prepare, agent)
                .AddEdge(agent, finish)
                .WithOutputFrom(finish)
                .Build(),
            "report",
            cancellationToken: Token
        );

        Assert.Equal(2, events.OfType<WorkflowOutputEvent>().Count());
        Assert.Equal(new Outcome("Draft: report"), events.Output<Outcome>());
        Assert.Equal("Draft: report", events.Output<AgentResponse>()?.Text);
    }

    private static Task<IReadOnlyList<WorkflowEvent>> YieldAsync(params object[] outputs)
    {
        var yield = new Yield(outputs);
        return NativeWorkflowExecution.StartWithoutCheckpointsAsync(
            new WorkflowBuilder(yield).WithOutputFrom(yield).Build(),
            "input",
            cancellationToken: Token
        );
    }

    private sealed record Outcome(string Text);

    [YieldsOutput(typeof(Outcome))]
    [YieldsOutput(typeof(string))]
    [YieldsOutput(typeof(int))]
    private sealed class Yield(object[] outputs) : Executor<string>("yield")
    {
        public override async ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            foreach (var output in outputs)
                await context.YieldOutputAsync(output, cancellationToken);
        }
    }

    [SendsMessage(typeof(List<ChatMessage>))]
    [SendsMessage(typeof(TurnToken))]
    private sealed class Prepare() : Executor<string>("prepare")
    {
        public override async ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            await context.SendMessageAsync(
                new List<ChatMessage> { new(ChatRole.User, input) },
                cancellationToken: cancellationToken
            );
            await context.SendMessageAsync(
                new TurnToken(emitEvents: false),
                cancellationToken: cancellationToken
            );
        }
    }

    private sealed class Finish()
        : ChatProtocolExecutor("finish", new() { AutoSendTurnToken = false })
    {
        protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder protocolBuilder) =>
            base.ConfigureProtocol(protocolBuilder).YieldsOutput<Outcome>();

        protected override ValueTask TakeTurnAsync(
            List<ChatMessage> messages,
            IWorkflowContext context,
            bool? emitEvents,
            CancellationToken cancellationToken = default
        ) =>
            context.YieldOutputAsync(
                new Outcome(string.Concat(messages.Select(x => x.Text))),
                cancellationToken
            );
    }
}
