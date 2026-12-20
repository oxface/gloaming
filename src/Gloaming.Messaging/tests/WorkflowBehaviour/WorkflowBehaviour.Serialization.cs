using System.Text.Json;
using System.Text.Json.Serialization;
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

public abstract partial class WorkflowBehaviour
{
    [Fact]
    public async Task MaximumReplyPayloadDepthSurvivesRetainedLedgerAndDuplicateRecovery()
    {
        var connection = await Database();
        var definition = new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
            "deep-reply",
            1,
            new(JsonSerializerDefaults.Web)
        )
            .StartWith(
                (context, input) =>
                    WorkflowTurn.Request(
                        new WorkspaceState(Guid.NewGuid(), true, "pending"),
                        Command(context, input),
                        "deep"
                    )
            )
            .OnReply<DeepReply>("deep", "deep", 1, (_, state, _) =>
                WorkflowTurn.Complete(state with { Phase = "done" })
            )
            .Build();
        var key = new WorkflowKey(Guid.NewGuid());
        WorkflowSnapshot<WorkspaceState> first;
        await using (var database = Context(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            first = await Runner(database, definition).StartAsync(key, new("workspace"), Token);
            await database.SaveChangesAsync(Token);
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
            var result = await Runner(database, definition).HandleReplyAsync(key, reply, Token);

            Assert.Equal("done", result.State.Phase);
            Assert.Equal(2, result.Version);
            await database.SaveChangesAsync(Token);
            await transaction.CommitAsync(Token);
        }
    }

    [Fact]
    public async Task DefinitionFreezesBindingsAndCopiesConsumerJsonOptions()
    {
        var connection = await Database();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var builder = new WorkflowBuilder<SetupWorkspace, WorkspaceState>(
            "frozen",
            1,
            json
        ).StartWith(
            (context, input) =>
                WorkflowTurn.Request(
                    new WorkspaceState(Guid.NewGuid(), true, "pending"),
                    Command(context, input),
                    "late"
                )
        );
        var frozen = builder.Build();
        // Changes to the builder or original options cannot change a definition already used for persistence.
        builder.OnReply<ResourceReply>("late", "ready", 1, (context, state, reply) =>
            WorkflowTurn.Complete(state)
        );
        json.PropertyNamingPolicy = null;
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            var frozenRunner = Runner(db, frozen);
            Assert.Equal(
                "A request must retain execution identity/tenant/correlation and name a reply binding.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        frozenRunner.StartAsync(new(Guid.NewGuid()), new("workspace"), Token)
                    )
                ).Message
            );
            Assert.Empty(db.ChangeTracker.Entries());
        }

        // The failed operation latched its context lease, so the later definition runs in a fresh one.
        await using var fresh = Context(connection);
        await using var write = await fresh.Database.BeginTransactionAsync(Token);
        var laterRunner = Runner(fresh, builder.Build());
        await laterRunner.StartAsync(new(Guid.NewGuid()), new("workspace"), Token);
        await fresh.SaveChangesAsync(Token);
        await write.CommitAsync(Token);
        var stored = await fresh.Set<WorkflowInstanceRecord>().SingleAsync(Token);
        Assert.Equal("workspace", stored.InitialInput.GetProperty("name").GetString());
        Assert.False(stored.InitialInput.TryGetProperty("Name", out _));
    }

    [Fact]
    public async Task StateSerializationFailureLeavesLoadedProcessAndOutgoingWorkUntouched()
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
                (context, input) =>
                    WorkflowTurn.Request(
                        new WorkspaceState(Guid.NewGuid(), true, "initial"),
                        Command(context, input),
                        "ready"
                    )
            )
            .OnReply<ResourceReply>("ready", "ready", 1, (context, state, reply) =>
                WorkflowTurn.Request(
                    state with
                    {
                        Phase = "changed",
                    },
                    Command(context, new SetupWorkspace("next")),
                    "ready"
                )
            )
            .Build();
        var key = new WorkflowKey(Guid.NewGuid());
        WorkflowSnapshot<WorkspaceState> first;
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            first = await Runner(db, definition).StartAsync(key, new("workspace"), Token);
            await db.SaveChangesAsync(Token);
            await tx.CommitAsync(Token);
        }

        await using var fresh = Context(connection);
        await using var write = await fresh.Database.BeginTransactionAsync(Token);
        var runner = Runner(fresh, definition);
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
        await Assert.ThrowsAsync<JsonException>(() => runner.HandleReplyAsync(key, reply, Token));
        AssertNothingTrackedChanged(fresh);
        Assert.Equal(FailedState, await RejectedSave(fresh, asynchronous: true));
        await write.RollbackAsync(Token);
        Assert.Equal(first, await runner.ReadAsync(key, Token));
        Assert.Equal(1, await Outgoing(fresh));
    }

    // Consumer input and state are read back at the admission depth on every database; a
    // definition whose options write deeper documents stores a process it cannot read.
    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    public async Task StoredInputAndStateAreReadToTheAdmissionDepth(int depth)
    {
        var connection = await Database();
        var definition = new WorkflowBuilder<Nested, Nested>(
            "nested",
            1,
            new(JsonSerializerDefaults.Web) { MaxDepth = 128 }
        )
            .StartWith((_, input) => WorkflowTurn.Complete(input))
            .Build();
        var key = new WorkflowKey(Guid.NewGuid());
        var input = new Nested(
            JsonElement.Parse(new string('[', depth - 1) + new string(']', depth - 1))
        );
        await using (var db = Context(connection))
        {
            await using var tx = await db.Database.BeginTransactionAsync(Token);
            await Runner(db, definition).StartAsync(key, input, Token);
            await db.SaveChangesAsync(Token);
            await tx.CommitAsync(Token);
        }

        await using var fresh = Context(connection);
        var read = () => Runner(fresh, definition).ReadAsync(key, Token);
        if (depth <= 64)
            Assert.True(JsonElement.DeepEquals(input.Data, (await read())!.State.Data));
        else
            Assert.Contains(
                "maximum configured depth of 64",
                (await Assert.ThrowsAnyAsync<JsonException>(read)).Message
            );
    }

    private static OutgoingMessage Command(WorkflowContext context, SetupWorkspace input) =>
        OutgoingMessage.FromPayload(
            context.CommandId,
            "resource",
            "resource",
            1,
            input,
            WorkspaceMethods.Json,
            correlationId: context.Key.Id.ToString("D")
        );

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
}
