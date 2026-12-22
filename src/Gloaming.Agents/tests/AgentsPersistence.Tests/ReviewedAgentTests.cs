using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Gloaming.Agents.TestSupport;
using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Persistence.Tests;

public sealed class ReviewedAgentTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ResumedReview_FromASelectedCheckpoint_KeepsOnlyItsBranchAndAcceptsOrDiscardsWithoutAModelCall()
    {
        var directory = Path.Combine(Path.GetTempPath(), "reviewed-agent-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var client = new ScriptedClient();
            var first = await StartAsync(directory, client, Token);
            Assert.Single(client.Inputs);
            Assert.Equal("Draft: original", Pending(first).Proposal);
            Assert.Single(first.OfType<AgentResponseEvent>());
            Assert.Empty(first.OfType<AgentResponseUpdateEvent>());

            // A freshly constructed graph, agent and store restore the selected earlier checkpoint.
            var later = await RespondAsync(directory, client, first, new("refine", "later"), Token);
            Assert.Equal(2, client.Inputs.Count);
            Assert.Equal("Draft: later", Pending(later).Proposal);
            Assert.Contains("original", client.Inputs[^1], StringComparison.Ordinal);

            var branch = await RespondAsync(
                directory,
                client,
                first,
                new("refine", "branch"),
                Token
            );
            Assert.Equal(3, client.Inputs.Count);
            Assert.Contains("original", client.Inputs[^1], StringComparison.Ordinal);
            Assert.DoesNotContain("later", client.Inputs[^1], StringComparison.Ordinal);
            Assert.Equal("Draft: branch", Pending(branch).Proposal);

            var accepted = await RespondAsync(directory, client, branch, new("accept"), Token);
            Assert.Equal("accepted:Draft: branch", Output(accepted));
            Assert.Empty(accepted.OfType<RequestInfoEvent>());
            Assert.Equal(3, client.Inputs.Count);

            var discarded = await RespondAsync(directory, client, later, new("discard"), Token);
            Assert.Equal("discarded", Output(discarded));
            Assert.Empty(discarded.OfType<RequestInfoEvent>());
            Assert.Equal(3, client.Inputs.Count);

            using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                NativeWorkflowExecution.ResumeAsync<OtherRequest, Response>(
                    Build(client),
                    Head(first),
                    NativeWorkflowExecution.Checkpoints(store),
                    Request(first).RequestId,
                    new("accept"),
                    cancellationToken: Token
                )
            );
            Assert.Equal(
                "The selected typed request is not pending at this checkpoint.",
                error.Message
            );
            Assert.Equal(3, client.Inputs.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoredCheckpoint_WithOrWithoutACallerNamingPolicy_UsesCamelCasePropertyNames(
        bool callerNamingPolicy
    )
    {
        var directory = Path.Combine(Path.GetTempPath(), "reviewed-agent-naming-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
            var options = callerNamingPolicy
                ? new JsonSerializerOptions
                {
                    TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
                    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper,
                }
                : null;
            var events = await NativeWorkflowExecution.StartAsync(
                Build(new ScriptedClient()),
                new Input("original"),
                NativeWorkflowExecution.Checkpoints(store, options),
                cancellationToken: Token
            );

            var head = Head(events);
            var stored = await store.RetrieveCheckpointAsync(head.SessionId, head);
            var pending = Assert.Single(
                stored.GetProperty("runnerData").GetProperty("outstandingRequests").EnumerateArray()
            );
            Assert.Equal(Request(events).RequestId, pending.GetProperty("requestId").GetString());
            Assert.Equal(
                """{"proposal":"Draft: original"}""",
                pending.GetProperty("data").GetProperty("value").GetRawText()
            );
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ReorderedCheckpointMetadata_OnResume_IsAcceptedOnlyIfOutOfOrderMetadataIsAllowed()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "reviewed-agent-metadata-" + Guid.NewGuid()
        );
        Directory.CreateDirectory(directory);
        try
        {
            var client = new ScriptedClient();
            using var files = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
            var store = new MetadataLastStore(files);
            var first = await NativeWorkflowExecution.StartAsync(
                Build(client),
                new Input("original"),
                NativeWorkflowExecution.Checkpoints(store),
                cancellationToken: Token
            );

            var head = Head(first);
            var edge = (await files.RetrieveCheckpointAsync(head.SessionId, head))
                .GetProperty("workflow")
                .GetProperty("edges")
                .GetProperty("consumer-input")[0];
            Assert.Equal("$type", edge.EnumerateObject().Last().Name);

            var strictOrder = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
            };
            var error = await Assert.ThrowsAsync<JsonException>(() =>
                NativeWorkflowExecution.ResumeAsync<Review, Response>(
                    Build(client),
                    head,
                    NativeWorkflowExecution.Checkpoints(store, strictOrder),
                    Request(first).RequestId,
                    new("accept"),
                    cancellationToken: Token
                )
            );
            // System.Text.Json 11 writes a `$` name in bracket notation: ...[0]['$type'].
            Assert.EndsWith("['$type']", error.Path, StringComparison.Ordinal);

            var accepted = await NativeWorkflowExecution.ResumeAsync<Review, Response>(
                Build(client),
                head,
                NativeWorkflowExecution.Checkpoints(store),
                Request(first).RequestId,
                new("accept"),
                cancellationToken: Token
            );
            Assert.Equal("accepted:Draft: original", Output(accepted));
            Assert.Single(client.Inputs);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ModelFailure_InAReviewTurn_IsWrappedAndProducesNoRequestOrOutput()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "reviewed-agent-failure-" + Guid.NewGuid()
        );
        Directory.CreateDirectory(directory);
        try
        {
            var observed = new RecordedEvents();
            var failure = new InvalidOperationException("scripted-provider-failure");
            var client = new ScriptedClient { BeforeResponse = _ => throw failure };
            using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
            var thrown = await Assert.ThrowsAsync<WorkflowTurnFailedException>(() =>
                NativeWorkflowExecution.StartAsync(
                    Build(client),
                    new Input("failure"),
                    NativeWorkflowExecution.Checkpoints(store),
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
            Assert.Empty(observed.Events.OfType<RequestInfoEvent>());
            Assert.Empty(observed.Events.OfType<WorkflowOutputEvent>());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ModelCall_OnCallerCancellation_IsStoppedAndTheTurnEndsCancelled()
    {
        var directory = Path.Combine(Path.GetTempPath(), "reviewed-agent-cancel-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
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
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            }
            finally
            {
                await cancellation.CancelAsync();
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                run.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            Assert.True(
                stopped.Task.IsCompletedSuccessfully,
                "Native cancellation must reach the provider."
            );
            Assert.Empty(client.Inputs);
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
        Assert.Single(events.OfType<RequestInfoEvent>()).Request;

    private static Review Pending(IReadOnlyList<WorkflowEvent> events)
    {
        Assert.True(
            Request(events).TryGetDataAs<Review>(out var review),
            "Expected a typed review request."
        );
        return review!;
    }

    private static string Output(IReadOnlyList<WorkflowEvent> events) =>
        Assert.IsType<string>(Assert.Single(events.OfType<WorkflowOutputEvent>()).Data);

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
                    var proposal = await context.ReadStateAsync<string>(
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

    // Moves each `$type` after its sibling properties, as a reordering document store would.
    private sealed class MetadataLastStore(ICheckpointStore<JsonElement> inner)
        : ICheckpointStore<JsonElement>
    {
        public ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(
            string sessionId,
            CheckpointInfo? withParent = null
        ) => inner.RetrieveIndexAsync(sessionId, withParent);

        public ValueTask<CheckpointInfo> CreateCheckpointAsync(
            string sessionId,
            JsonElement value,
            CheckpointInfo? parent = null
        )
        {
            var node = JsonNode.Parse(value.GetRawText());
            MoveMetadataLast(node);
            return inner.CreateCheckpointAsync(
                sessionId,
                JsonSerializer.SerializeToElement(node),
                parent
            );
        }

        public ValueTask<JsonElement> RetrieveCheckpointAsync(
            string sessionId,
            CheckpointInfo key
        ) => inner.RetrieveCheckpointAsync(sessionId, key);

        private static void MoveMetadataLast(JsonNode? node)
        {
            switch (node)
            {
                case JsonArray array:
                    foreach (var item in array)
                        MoveMetadataLast(item);

                    break;
                case JsonObject value:
                    foreach (var property in value)
                        MoveMetadataLast(property.Value);

                    if (value.TryGetPropertyValue("$type", out var type))
                    {
                        value.Remove("$type");
                        value.Add("$type", type);
                    }

                    break;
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
