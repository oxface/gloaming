using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.WorkflowBehaviour;

public abstract partial class WorkflowBehaviour
{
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
                (context, input) =>
                    WorkflowTurn.Request(
                        new WorkspaceState(Guid.NewGuid(), true, "pending"),
                        Command(context, input),
                        "ready"
                    )
            )
            .OnReply<ResourceReply>("ready", "ready", 1, (_, state, _) =>
            {
                handled = true;
                return WorkflowTurn.Complete(state);
            })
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
