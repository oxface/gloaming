using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Gloaming.Agents.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.Extensions.AI;

namespace Gloaming.Agents.Tests;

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
            Assert.Equal("Draft: original", Pending(first).Data.Proposal);
            Assert.Single(first.OfType<AgentResponseEvent>());
            Assert.Empty(first.OfType<AgentResponseUpdateEvent>());

            // A freshly constructed graph, agent and store restore the selected earlier checkpoint.
            var later = await RespondAsync(directory, client, first, new("refine", "later"), Token);
            Assert.Equal(2, client.Inputs.Count);
            Assert.Equal("Draft: later", Pending(later).Data.Proposal);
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
            Assert.Equal("Draft: branch", Pending(branch).Data.Proposal);

            var accepted = await RespondAsync(directory, client, branch, new("accept"), Token);
            Assert.Equal("accepted:Draft: branch", accepted.Output<string>());
            Assert.Empty(accepted.OfType<RequestInfoEvent>());
            Assert.Equal(3, client.Inputs.Count);

            var discarded = await RespondAsync(directory, client, later, new("discard"), Token);
            Assert.Equal("discarded", discarded.Output<string>());
            Assert.Empty(discarded.OfType<RequestInfoEvent>());
            Assert.Equal(3, client.Inputs.Count);

            using var store = new FileSystemJsonCheckpointStore(new DirectoryInfo(directory));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                NativeWorkflowExecution.ResumeAsync<OtherRequest, Response>(
                    Build(client),
                    Pending(first).Checkpoint,
                    store,
                    Pending(first).RequestId,
                    new("accept"),
                    cancellationToken: Token
                )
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
                store,
                serializerOptions: options,
                cancellationToken: Token
            );

            var head = Pending(events).Checkpoint;
            var stored = await store.RetrieveCheckpointAsync(head.SessionId, head);
            var pending = Assert.Single(
                stored.GetProperty("runnerData").GetProperty("outstandingRequests").EnumerateArray()
            );
            Assert.Equal(Pending(events).RequestId, pending.GetProperty("requestId").GetString());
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

    // MAF writes with options of its own, and takes this one setting from those of the turn.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoredCheckpoint_OfAStart_IsWrittenWithTheOutOfOrderSettingOfItsOptions(
        bool strictOrder
    )
    {
        var store = new MemoryCheckpointStore();
        var options = strictOrder
            ? new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
            }
            : null;
        var ask = new AskForSettings();
        var port = RequestPort.Create<SettingsRequest, string>("settings");

        var events = await NativeWorkflowExecution.StartAsync(
            new WorkflowBuilder(ask).AddEdge(ask, port).Build(),
            "input",
            store,
            serializerOptions: options,
            cancellationToken: Token
        );

        var head = events.PendingRequest<SettingsRequest>()?.Checkpoint;
        Assert.NotNull(head);
        var stored = await store.RetrieveCheckpointAsync(head.SessionId, head);
        var request = Assert.Single(
            stored.GetProperty("runnerData").GetProperty("outstandingRequests").EnumerateArray()
        );
        Assert.Equal(
            !strictOrder,
            request
                .GetProperty("data")
                .GetProperty("value")
                .GetProperty("allowsOutOfOrder")
                .GetBoolean()
        );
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
                store,
                cancellationToken: Token
            );

            var head = Pending(first).Checkpoint;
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
                    store,
                    Pending(first).RequestId,
                    new("accept"),
                    serializerOptions: strictOrder,
                    cancellationToken: Token
                )
            );
            // System.Text.Json 11 writes a `$` name in bracket notation: ...[0]['$type'].
            Assert.EndsWith("['$type']", error.Path, StringComparison.Ordinal);

            var accepted = await NativeWorkflowExecution.ResumeAsync<Review, Response>(
                Build(client),
                head,
                store,
                Pending(first).RequestId,
                new("accept"),
                cancellationToken: Token
            );
            Assert.Equal("accepted:Draft: original", accepted.Output<string>());
            Assert.Single(client.Inputs);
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
            store,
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
            Pending(events).Checkpoint,
            store,
            Pending(events).RequestId,
            response,
            cancellationToken: token
        );
    }

    private static PendingWorkflowRequest<Review> Pending(IReadOnlyList<WorkflowEvent> events) =>
        Assert.IsType<PendingWorkflowRequest<Review>>(events.PendingRequest<Review>());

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

    [JsonConverter(typeof(SettingsConverter))]
    private sealed record SettingsRequest;

    // Stores the setting that it is called with.
    private sealed class SettingsConverter : JsonConverter<SettingsRequest>
    {
        public override SettingsRequest Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options
        ) => throw new NotSupportedException();

        public override void Write(
            Utf8JsonWriter writer,
            SettingsRequest value,
            JsonSerializerOptions options
        )
        {
            writer.WriteStartObject();
            writer.WriteBoolean("allowsOutOfOrder", options.AllowOutOfOrderMetadataProperties);
            writer.WriteEndObject();
        }
    }

    [SendsMessage(typeof(SettingsRequest))]
    private sealed class AskForSettings() : Executor<string>("ask-for-settings")
    {
        public override ValueTask HandleAsync(
            string input,
            IWorkflowContext context,
            CancellationToken cancellationToken = default
        ) => context.SendMessageAsync(new SettingsRequest(), cancellationToken: cancellationToken);
    }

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
}
