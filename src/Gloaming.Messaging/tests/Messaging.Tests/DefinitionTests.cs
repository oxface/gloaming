using System.Text.Json;
using Gloaming.Messaging.TestSupport;

namespace Gloaming.Messaging.Tests;

public sealed class DefinitionTests
{
    public sealed record Input(string Name);

    public sealed record State(string Value);

    public sealed record Reply(bool Success);

    // Stored operations are read back by these names, so renaming a member must not change them.
    [Fact]
    public void Operations_AnsweredAndPending_AreWrittenUnderTheFixedNames() =>
        Assert.Equal(
            """{"Protocol":1,"Operations":[{"CommandId":"00000000-0000-0000-0000-000000000076","ContinuationName":"ready","RequestName":"resource.create","Outcome":{"ProducerKey":"resources","MessageName":"resource.ready","SchemaVersion":2,"Payload":{"Success":true}}},{"CommandId":"00000000-0000-0000-0000-000000000077","ContinuationName":"activated","RequestName":"resource.activate","Outcome":null}]}""",
            WorkflowJson.WriteLedger([
                new(
                    Guid.Parse("00000000-0000-0000-0000-000000000076"),
                    "ready",
                    "resource.create",
                    new("resources", "resource.ready", 2, JsonElement.Parse("""{"Success":true}"""))
                ),
                new(
                    Guid.Parse("00000000-0000-0000-0000-000000000077"),
                    "activated",
                    "resource.activate",
                    Outcome: null
                ),
            ])
        );

    [Fact]
    public void StartBinding_MissingOrRepeated_IsRejected()
    {
        var builder = Builder();
        Assert.Throws<InvalidOperationException>(() => builder.Build());
        builder.StartWith(
            new StartHandler<Input, State>(
                (context, input) => WorkflowTurn.Complete(new State(input.Name))
            )
        );
        Assert.Throws<InvalidOperationException>(() =>
            builder.StartWith(
                new StartHandler<Input, State>(
                    (context, input) => WorkflowTurn.Complete(new State(input.Name))
                )
            )
        );
        Assert.Equal("setup", builder.Build().WorkflowType);
    }

    [Fact]
    public void ContinuationName_ReusedByASignalOrAnotherReply_IsRejected()
    {
        var builder = Builder()
            .OnReply<Reply>(
                "ready",
                "resource.ready",
                1,
                new ReplyHandler<State, Reply>(
                    (context, state, reply) => WorkflowTurn.Complete(state)
                )
            );
        Assert.Throws<InvalidOperationException>(() =>
            builder.OnSignal<Input>(
                "ready",
                new SignalHandler<State, Input>(
                    (context, state, input) => WorkflowTurn.Complete(state)
                )
            )
        );
        Assert.Throws<InvalidOperationException>(() =>
            builder.OnReply<Reply>(
                "ready",
                "other",
                2,
                new ReplyHandler<State, Reply>(
                    (context, state, reply) => WorkflowTurn.Complete(state)
                )
            )
        );
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void DefinitionOrWireVersion_ZeroOrNegative_IsRejected(int version)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new WorkflowBuilder<Input, State>("setup", version, new())
        );
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Builder()
                .OnReply<Reply>(
                    "ready",
                    "ready",
                    version,
                    new ReplyHandler<State, Reply>(
                        (context, state, reply) => WorkflowTurn.Complete(state)
                    )
                )
        );
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void ContinuationName_EmptyOrBlank_IsRejected(string name)
    {
        var refusal = Assert.Throws<ArgumentException>(() =>
            Builder()
                .OnSignal<Input>(
                    name,
                    new SignalHandler<State, Input>(
                        (context, state, input) => WorkflowTurn.Complete(state)
                    )
                )
        );
        Assert.Equal("continuationName", refusal.ParamName);
        Assert.Throws<ArgumentException>(() => WorkflowTurn.WaitForInput(new State("value"), name));
    }

    // The type is a key column, so it follows the rule for stored keys.
    [Theory]
    [InlineData("")]
    [InlineData("setup ")]
    public void WorkflowType_EmptyOrEndingInASpace_IsRejected(string type) =>
        Assert.Throws<ArgumentException>(() =>
            new WorkflowBuilder<Input, State>(type, 1, new(JsonSerializerDefaults.Web))
        );

    [Fact]
    public void WorkflowTurn_WithANullStateOrRequest_IsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => WorkflowTurn.Complete<State>(null!));
        Assert.Throws<ArgumentNullException>(() =>
            WorkflowTurn.Request(new State("value"), null!, "ready")
        );
    }

    [Fact]
    public void WorkflowStatus_OfZero_IsNotDefined() =>
        Assert.False(Enum.IsDefined((WorkflowStatus)0));

    private static WorkflowBuilder<Input, State> Builder() =>
        new("setup", 1, new(JsonSerializerDefaults.Web));
}
