using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;

namespace Gloaming.Agents.Tests;

// Each store checks its budget when it is constructed, before anything opens a database.
public sealed class StoreBudgetTests
{
    private const string Unused = "Host=unused;Database=unused;Username=unused";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task CheckpointBudget_ZeroOrNegative_IsRejectedNamingItsParameter(int maxBytes)
    {
        await using var database = DemoContext.Open(Unused);

        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                maxCheckpointBytes: maxBytes,
                cancellationToken: Token
            )
        );

        Assert.Equal("maxCheckpointBytes", error.ParamName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task SnapshotBudget_ZeroOrNegative_IsRejectedNamingItsParameter(int maxBytes)
    {
        await using var database = DemoContext.Open(Unused);

        var rejected = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EfChatHistoryProvider<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                "editor",
                maxSnapshotBytes: maxBytes
            )
        );

        Assert.Equal("maxSnapshotBytes", rejected.ParamName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task TranscriptBudget_ZeroOrNegative_IsRejectedNamingItsParameter(int maxBytes)
    {
        await using var database = DemoContext.Open(Unused);

        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EfConversationTranscript<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                maxBytes
            )
        );

        Assert.Equal("maxPayloadBytes", error.ParamName);
    }
}
