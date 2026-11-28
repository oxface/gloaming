using System.Runtime.CompilerServices;
using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.AI;

namespace ReviewedAgentConsumer;

// This independent consumer is also compiled outside the checkout using only NuGet packages.
public static class ReviewedAgentJourney
{
    public static async Task ReviewAsync(CancellationToken token)
    {
        var directory = Path.Combine(Path.GetTempPath(), "reviewed-agent-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var client = new ScriptedClient();
            var first = await StartAsync(directory, client, token);
            Require(client.Inputs.Count == 1, "Start must execute one provider turn.");
            var initial = Pending(first);
            Require(initial.Proposal == "Draft: original", "Review must contain the agent result.");
            Require(first.OfType<AgentResponseEvent>().Count() == 1, "Emit the agent response.");
            Require(!first.OfType<AgentResponseUpdateEvent>().Any(), "Do not emit agent updates.");

            // A freshly constructed graph, agent and store restore the selected earlier checkpoint.
            var later = await RespondAsync(directory, client, first, new("refine", "later"), token);
            Require(client.Inputs.Count == 2, "Refinement must execute exactly one new turn.");
            Require(
                Pending(later).Proposal == "Draft: later",
                "Refinement must request review again."
            );
            Require(
                client.Inputs[^1].Contains("original", StringComparison.Ordinal),
                "Retain history."
            );
            var branch = await RespondAsync(
                directory,
                client,
                first,
                new("refine", "branch"),
                token
            );
            Require(client.Inputs.Count == 3, "Branch refinement must execute exactly one turn.");
            Require(
                client.Inputs[^1].Contains("original", StringComparison.Ordinal),
                "Select earlier history."
            );
            Require(
                !client.Inputs[^1].Contains("later", StringComparison.Ordinal),
                "Never load latest history."
            );
            Require(
                Pending(branch).Proposal == "Draft: branch",
                "Keep the selected branch proposal."
            );

            var accepted = await RespondAsync(directory, client, branch, new("accept"), token);
            Require(
                Output(accepted) == "accepted:Draft: branch",
                "Decision output must be exposed."
            );
            Require(
                !accepted.OfType<RequestInfoEvent>().Any(),
                "Acceptance must terminate review."
            );
            Require(client.Inputs.Count == 3, "Acceptance must make no provider call.");
            var discarded = await RespondAsync(directory, client, later, new("discard"), token);
            Require(
                Output(discarded) == "discarded",
                "Discard must use the selected pending request."
            );
            Require(!discarded.OfType<RequestInfoEvent>().Any(), "Discard must terminate review.");
            Require(client.Inputs.Count == 3, "Discard must make no provider call.");

            using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
            try
            {
                await NativeWorkflowExecution.ResumeAsync<OtherRequest, Response>(
                    Build(client),
                    Head(first),
                    NativeWorkflowExecution.Checkpoints(store),
                    Request(first).RequestId,
                    new("accept"),
                    cancellationToken: token
                );
                throw new InvalidOperationException("An unrelated request type was accepted.");
            }
            catch (InvalidOperationException error)
                when (error.Message
                    == "The selected typed request is not pending at this checkpoint."
                )
            {
                Require(
                    client.Inputs.Count == 3,
                    "Wrong typed requests must not call the provider."
                );
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static async Task FailureAsync(CancellationToken token)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "reviewed-agent-failure-" + Guid.NewGuid()
        );
        Directory.CreateDirectory(directory);
        try
        {
            var observed = new List<WorkflowEvent>();
            var client = new ScriptedClient
            {
                BeforeResponse = _ =>
                    throw new InvalidOperationException("scripted-provider-failure"),
            };
            using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
            Exception? failure = null;
            try
            {
                await NativeWorkflowExecution.StartAsync(
                    Build(client),
                    new Input("failure"),
                    NativeWorkflowExecution.Checkpoints(store),
                    observed.Add,
                    token
                );
            }
            catch (Exception error)
            {
                failure = error;
            }

            Require(failure is not null, "Provider failure must propagate.");
            Require(
                observed.Any(x => x is WorkflowErrorEvent or ExecutorFailedEvent),
                "Observe native failure."
            );
            Require(
                !observed.OfType<RequestInfoEvent>().Any(),
                "Failure cannot produce successful review."
            );
            Require(
                !observed.OfType<WorkflowOutputEvent>().Any(),
                "Failure cannot produce a decision."
            );
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static async Task CancellationAsync(CancellationToken token)
    {
        var directory = Path.Combine(Path.GetTempPath(), "reviewed-agent-cancel-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var entered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var stopped = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var client = new ScriptedClient
            {
                BeforeResponse = async turnToken =>
                {
                    entered.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, turnToken);
                    }
                    finally
                    {
                        stopped.TrySetResult();
                    }
                },
            };
            using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
            var run = NativeWorkflowExecution.StartAsync(
                Build(client),
                new Input("cancel"),
                NativeWorkflowExecution.Checkpoints(store),
                cancellationToken: cancellation.Token
            );
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            }
            finally
            {
                await cancellation.CancelAsync();
            }

            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(10), token);
                throw new InvalidOperationException("Cancellation returned success.");
            }
            catch (OperationCanceledException)
            {
                Require(stopped.Task.IsCompleted, "Native cancellation must reach the provider.");
                Require(client.Inputs.Count == 0, "Cancelled work cannot produce a proposal.");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<IReadOnlyList<WorkflowEvent>> StartAsync(
        string directory,
        ScriptedClient client,
        CancellationToken token
    )
    {
        using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
        return await NativeWorkflowExecution.StartAsync(
            Build(client),
            new Input("original"),
            NativeWorkflowExecution.Checkpoints(store),
            cancellationToken: token
        );
    }

    private static async Task<IReadOnlyList<WorkflowEvent>> RespondAsync(
        string directory,
        ScriptedClient client,
        IReadOnlyList<WorkflowEvent> events,
        Response response,
        CancellationToken token
    )
    {
        using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
        return await NativeWorkflowExecution.ResumeAsync<Review, Response>(
            Build(client),
            Head(events),
            NativeWorkflowExecution.Checkpoints(store),
            Request(events).RequestId,
            response,
            cancellationToken: token
        );
    }

    private static CheckpointInfo Head(IReadOnlyList<WorkflowEvent> events) =>
        events.OfType<SuperStepCompletedEvent>().Last().CompletionInfo!.Checkpoint!;

    private static ExternalRequest Request(IReadOnlyList<WorkflowEvent> events) =>
        events.OfType<RequestInfoEvent>().Single().Request;

    private static Review Pending(IReadOnlyList<WorkflowEvent> events) =>
        Request(events).TryGetDataAs<Review>(out var review)
            ? review
            : throw new InvalidOperationException("Expected a typed review request.");

    private static string Output(IReadOnlyList<WorkflowEvent> events) =>
        (string)events.OfType<WorkflowOutputEvent>().Single().Data!;

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static Workflow Build(ScriptedClient client)
    {
        var prepare = new Prepare();
        var agent = new ChatClientAgent(
            client,
            new ChatClientAgentOptions { Id = "independent-editor-v1", Name = "IndependentEditor" }
        );
        var result = new Result();
        var review = RequestPort.Create<Review, Response>("consumer-review");
        var decide = new Decide();
        var binding = new AIAgentBinding(
            agent,
            new AIAgentHostOptions
            {
                ForwardIncomingMessages = false,
                EmitAgentUpdateEvents = false,
                EmitAgentResponseEvents = true,
            }
        );
        return new WorkflowBuilder(prepare)
            .WithName("independent-review-v1")
            .AddEdge(prepare, binding)
            .AddEdge(binding, result)
            .AddEdge(result, review)
            .AddEdge(review, decide)
            .AddEdge(decide, prepare)
            .WithOutputFrom(decide)
            .Build();
    }

    public sealed record Input(string Text);

    public sealed record Review(string Proposal);

    public sealed record OtherRequest(string Proposal);

    public sealed record Response(string Decision, string Feedback = "");

    [SendsMessage(typeof(List<ChatMessage>))]
    [SendsMessage(typeof(TurnToken))]
    private sealed class Prepare() : Executor<Input>("consumer-input")
    {
        public override async ValueTask HandleAsync(
            Input input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            await context.SendMessageAsync(
                new List<ChatMessage> { new(ChatRole.User, input.Text) },
                cancellationToken: cancellationToken
            );
            await context.SendMessageAsync(
                new TurnToken(emitEvents: false),
                cancellationToken: cancellationToken
            );
        }
    }

    private sealed class Result()
        : ChatProtocolExecutor("consumer-result", new() { AutoSendTurnToken = false })
    {
        protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder builder) =>
            base.ConfigureProtocol(builder).SendsMessage<Review>();

        protected override async ValueTask TakeTurnAsync(
            List<ChatMessage> messages,
            IWorkflowContext context,
            bool? emitEvents,
            CancellationToken cancellationToken = default
        )
        {
            var proposal = string.Join("\n", messages.Select(x => x.Text));
            await context.QueueStateUpdateAsync(
                "proposal",
                proposal,
                "consumer-draft",
                cancellationToken
            );
            await context.SendMessageAsync(
                new Review(proposal),
                cancellationToken: cancellationToken
            );
        }
    }

    [SendsMessage(typeof(Input))]
    [YieldsOutput(typeof(string))]
    private sealed class Decide() : Executor<Response>("consumer-decision")
    {
        public override async ValueTask HandleAsync(
            Response response,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        )
        {
            switch (response.Decision)
            {
                case "refine":
                    await context.SendMessageAsync(
                        new Input(response.Feedback),
                        cancellationToken: cancellationToken
                    );
                    break;
                case "accept":
                    var proposal =
                        await context.ReadStateAsync<string>(
                            "proposal",
                            "consumer-draft",
                            cancellationToken
                        ) ?? throw new InvalidOperationException("No proposal retained.");
                    await context.YieldOutputAsync("accepted:" + proposal, cancellationToken);
                    break;
                case "discard":
                    await context.YieldOutputAsync("discarded", cancellationToken);
                    break;
                default:
                    throw new InvalidOperationException("Unsupported consumer decision.");
            }
        }
    }

    private sealed class ScriptedClient : IChatClient
    {
        public List<string> Inputs { get; } = [];
        public Func<CancellationToken, Task>? BeforeResponse { get; init; }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default
        )
        {
            if (BeforeResponse is not null)
                await BeforeResponse(cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            var values = messages.ToArray();
            Inputs.Add(string.Join("\n", values.Select(x => x.Text)));
            return new(new ChatMessage(ChatRole.Assistant, "Draft: " + values.Last().Text))
            {
                FinishReason = ChatFinishReason.Stop,
            };
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        )
        {
            foreach (
                var update in (
                    await GetResponseAsync(messages, options, cancellationToken)
                ).ToChatResponseUpdates()
            )
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
