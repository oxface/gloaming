using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;

namespace Gloaming.Agents.Tests;

// Which snapshots a serialized state refers to. HistoryRemovalBehaviour reads a session that MAF
// serialized, and WorkflowRemovalBehaviour a checkpoint that it wrote.
public sealed class SnapshotIdTests
{
    [Theory]
    [InlineData("""{"stateBag":{"gloaming:history:editor":{"sessionKey":"s","head":"a"}}}""", "a")]
    [InlineData(
        """{"gloaming:history:editor":{"head":"a"},"x":[{"gloaming:history:other agent":{"head":"b"}},{"gloaming:history:editor":{"head":"a"}}]}""",
        "a,b"
    )]
    [InlineData("""{"gloaming\u003Ahistory:editor":{"head":"a"}}""", "a")]
    // No snapshot stored yet, and values that are no state of the provider.
    [InlineData("""{"gloaming:history:editor":{"sessionKey":"s","head":null}}""", "")]
    [InlineData("""{"gloaming:history:editor":{"sessionKey":"s"}}""", "")]
    [InlineData("""{"text":"gloaming:history:editor","head":"a","gloaming:history:x":"b"}""", "")]
    [InlineData("null", "")]
    public void SnapshotIds_OfASerializedState_AreTheHeadsOfItsHistories(
        string state,
        string expected
    ) =>
        Assert.Equal(
            expected,
            string.Join(',', AgentHistoryRetention.ReadSnapshotIds(JsonElement.Parse(state)))
        );

    [Fact]
    public void SnapshotIds_OfAnUndefinedState_AreRefused() =>
        Assert.Equal(
            "state",
            Assert
                .Throws<ArgumentException>(() => AgentHistoryRetention.ReadSnapshotIds(default))
                .ParamName
        );
}
