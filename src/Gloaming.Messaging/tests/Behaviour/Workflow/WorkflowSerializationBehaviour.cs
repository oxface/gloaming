using System.Text.Json;
using System.Text.Json.Serialization;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

// What a workflow writes and reads as JSON: the input, the state and the replies, by the
// definition's own options and up to the depth limit.
public abstract class WorkflowSerializationBehaviour(WorkflowHarness harness)
    : WorkflowSuite(harness)
{
    [Fact]
    public async Task ReplyPayload_AtTheDepthLimit_IsStoredAndReadBackForADuplicate()
    {
        var connection = await Database();
        var definition = new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
            "deep-reply",
            1,
            new(JsonSerializerDefaults.Web)
        )
            .StartWith(
                new StartHandler<SetupWorkspace, WorkspaceState>(
                    (context, input) =>
                        WorkflowTurn.Request(
                            new WorkspaceState(Guid.NewGuid(), true, "pending"),
                            Command(context, input),
                            "deep"
                        )
                )
            )
            .OnReply<DeepReply>(
                "deep",
                "deep",
                1,
                new ReplyHandler<WorkspaceState, DeepReply>(
                    (_, state, _) => WorkflowTurn.Complete(state with { Phase = "done" })
                )
            )
            .Build();
        var key = new WorkflowKey(Guid.NewGuid());
        WorkflowSnapshot<WorkspaceState> first;
        await using (var database = Context(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            first = await Runner(definition)
                .StartAsync(transaction.GetDbTransaction(), key, new("workspace"), Token);
            await transaction.CommitAsync(Token);
        }

        using var document = JsonDocument.Parse(
            "{\"data\":" + new string('[', 63) + "1" + new string(']', 63) + "}"
        );
        var reply = new IncomingMessage(
            Guid.NewGuid(),
            "resources",
            "deep",
            1,
            document.RootElement,
            correlationId: key.Id.ToString("D"),
            causationId: first.PendingCommandId!.Value.ToString("D")
        );
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await using var database = Context(connection);
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var result = await Runner(definition)
                .HandleReplyAsync(transaction.GetDbTransaction(), key, reply, Token);

            Assert.Equal("done", result.State.Phase);
            Assert.Equal(2, result.Version);
            await transaction.CommitAsync(Token);
        }
    }

    [Fact]
    public async Task State_ThatFailsToSerialize_LeavesTheWorkflowAndOutboxUnchanged()
    {
        var connection = await Database();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        json.Converters.Add(new RejectChangedState());
        var definition = new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
            "serialization",
            1,
            json
        )
            .StartWith(
                new StartHandler<SetupWorkspace, WorkspaceState>(
                    (context, input) =>
                        WorkflowTurn.Request(
                            new WorkspaceState(Guid.NewGuid(), true, "initial"),
                            Command(context, input),
                            "ready"
                        )
                )
            )
            .OnReply<ResourceReply>(
                "ready",
                "ready",
                1,
                new ReplyHandler<WorkspaceState, ResourceReply>(
                    (context, state, reply) =>
                        WorkflowTurn.Request(
                            state with
                            {
                                Phase = "changed",
                            },
                            Command(context, new SetupWorkspace("next")),
                            "ready"
                        )
                )
            )
            .Build();
        var key = new WorkflowKey(Guid.NewGuid());
        WorkflowSnapshot<WorkspaceState> first;
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            first = await Runner(definition)
                .StartAsync(tx.GetDbTransaction(), key, new("workspace"), Token);
            await tx.CommitAsync(Token);
        }

        await using var fresh = Context(connection);
        await using var write = await fresh.Database.BeginTransactionAsync(Token);
        var runner = Runner(definition);
        var reply = new IncomingMessage(
            Guid.NewGuid(),
            "resources",
            "ready",
            1,
            JsonSerializer.SerializeToElement(
                new ResourceReply(first.State.ResourceId, true),
                WorkspaceMethods.Json
            ),
            correlationId: key.Id.ToString("D"),
            causationId: first.PendingCommandId!.Value.ToString("D")
        );
        await Assert.ThrowsAsync<JsonException>(() =>
            runner.HandleReplyAsync(write.GetDbTransaction(), key, reply, Token)
        );
        await write.CommitAsync(Token);
        Assert.Equal(first, await Read(fresh, runner, key));
        Assert.Equal(1, await Outgoing(fresh));
    }

    [Fact]
    public async Task Workflow_WithInputAndStateAtTheDepthLimit_IsReadBack()
    {
        var connection = await Database();
        var definition = Nesting((_, input) => WorkflowTurn.Complete(input));
        var key = new WorkflowKey(Guid.NewGuid());
        var input = new Nested(JsonElement.Parse(new string('[', 63) + new string(']', 63)));
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(definition).StartAsync(tx.GetDbTransaction(), key, input, Token);
            await tx.CommitAsync(Token);
        }

        await using var fresh = Context(connection);
        var read = await Read(fresh, Runner(definition), key);
        Assert.True(JsonElement.DeepEquals(input.Data, read!.State.Data));
    }

    // The definition's options write each of these values, and the reader or one of the databases
    // could not give it back.
    public static TheoryData<string> InadmissibleJson =>
        [
            new string('[', 64) + new string(']', 64),
            """
            "a\u0000b"
            """,
            """{"a":1,"a":2}""",
        ];

    [Theory]
    [MemberData(nameof(InadmissibleJson))]
    public async Task Input_ThatBreaksTheAdmissionRule_IsRefusedAndStoresNothing(string json)
    {
        bool started = false;
        var definition = Nesting(
            (_, input) =>
            {
                started = true;
                return WorkflowTurn.Complete(input);
            }
        );

        await AssertStartIsRefused(definition, new(JsonElement.Parse(json)));
        Assert.False(started);
    }

    [Theory]
    [MemberData(nameof(InadmissibleJson))]
    public Task State_ThatBreaksTheAdmissionRule_IsRefusedAndStoresNothing(string json) =>
        AssertStartIsRefused(
            Nesting(
                (context, _) =>
                    WorkflowTurn.Request(
                        new Nested(JsonElement.Parse(json)),
                        Command(context, new("workspace")),
                        "ready"
                    )
            ),
            new(JsonElement.Parse("{}"))
        );

    // Options that allow more depth than an admitted value can have.
    private static WorkflowDefinition<Nested, Nested> Nesting(
        Func<WorkflowContext, Nested, WorkflowTurn<Nested>> start
    ) =>
        new WorkflowBuilder<Nested, Nested>(
            "nested",
            1,
            new(JsonSerializerDefaults.Web) { MaxDepth = 128 }
        )
            .StartWith(new StartHandler<Nested, Nested>(start))
            .OnReply<ResourceReply>(
                "ready",
                "ready",
                1,
                new ReplyHandler<Nested, ResourceReply>(
                    (_, state, _) => WorkflowTurn.Complete(state)
                )
            )
            .Build();

    // Commits after the refusal, so anything the start wrote would be stored.
    private async Task AssertStartIsRefused(
        WorkflowDefinition<Nested, Nested> definition,
        Nested input
    )
    {
        var connection = await Database();
        await using var db = Context(connection);
        await using (var tx = await db.Database.BeginTransactionAsync(Token))
        {
            await Assert.ThrowsAnyAsync<JsonException>(() =>
                Runner(definition)
                    .StartAsync(tx.GetDbTransaction(), new(Guid.NewGuid()), input, Token)
            );
            await tx.CommitAsync(Token);
        }

        Assert.Equal(0, await Stored(db));
        Assert.Equal(0, await Outgoing(db));
    }

    private sealed record DeepReply(JsonElement Data);

    public sealed record Nested(JsonElement Data);

    private sealed class RejectChangedState : JsonConverter<WorkspaceState>
    {
        public override WorkspaceState Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options
        ) => JsonSerializer.Deserialize<WorkspaceState>(ref reader, WorkspaceMethods.Json)!;

        public override void Write(
            Utf8JsonWriter writer,
            WorkspaceState value,
            JsonSerializerOptions options
        )
        {
            if (value.Phase == "changed")
                throw new JsonException("Consumer serialization rejected the proposed state.");

            JsonSerializer.Serialize(writer, value, WorkspaceMethods.Json);
        }
    }

    // An envelope refuses a JSON null, so only the consumer's own converter can read one.
    [Fact]
    public async Task Reply_ReadAsNull_IsRejectedAndRecordsNoOutcomeOrRequest()
    {
        var connection = await Database();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        json.Converters.Add(new ReadsNull());
        bool handled = false;
        var definition = new WorkflowBuilder<SetupWorkspace, WorkspaceState>("null-reply", 1, json)
            .StartWith(
                new StartHandler<SetupWorkspace, WorkspaceState>(
                    (context, input) =>
                        WorkflowTurn.Request(
                            new WorkspaceState(Guid.NewGuid(), true, "pending"),
                            Command(context, input),
                            "ready"
                        )
                )
            )
            .OnReply<ResourceReply>(
                "ready",
                "ready",
                1,
                new ReplyHandler<WorkspaceState, ResourceReply>(
                    (_, state, _) =>
                    {
                        handled = true;
                        return WorkflowTurn.Complete(state);
                    }
                )
            )
            .Build();
        var key = new WorkflowKey(Guid.NewGuid());
        await using var db = Context(connection);
        WorkflowSnapshot<WorkspaceState> first;
        await using (var tx = await db.Database.BeginTransactionAsync(Token))
        {
            first = await Runner(definition)
                .StartAsync(tx.GetDbTransaction(), key, new("workspace"), Token);
            await tx.CommitAsync(Token);
        }

        var reply = new IncomingMessage(
            Guid.NewGuid(),
            "resources",
            "ready",
            1,
            JsonElement.Parse("{}"),
            correlationId: key.Id.ToString("D"),
            causationId: first.PendingCommandId!.Value.ToString("D")
        );
        await using (var tx = await db.Database.BeginTransactionAsync(Token))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                Runner(definition).HandleReplyAsync(tx.GetDbTransaction(), key, reply, Token)
            );
            await tx.CommitAsync(Token);
        }

        Assert.False(handled);
        Assert.Equal(first, await Read(db, Runner(definition), key));
        Assert.Equal(1, await Outgoing(db));
    }

    private sealed class ReadsNull : JsonConverter<ResourceReply>
    {
        public override ResourceReply? Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options
        )
        {
            reader.Skip();
            return null;
        }

        public override void Write(
            Utf8JsonWriter writer,
            ResourceReply value,
            JsonSerializerOptions options
        ) => throw new NotSupportedException();
    }
}
