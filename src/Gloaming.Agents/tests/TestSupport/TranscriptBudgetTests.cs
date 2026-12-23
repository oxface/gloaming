using System.Text.Json;
using AgentPersistenceDemo;
using Gloaming.Conversations.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.TestSupport;

public abstract partial class PersistenceTests
{
    [Theory]
    [InlineData(4096)]
    [InlineData(null)]
    public async Task TranscriptPayload_AtTheBudgetOrOneUtf8ByteOver_IsAdmittedOnlyAtTheBudget(
        int? configured
    )
    {
        // One MiB unless the store is given another budget.
        int budget = configured ?? 1024 * 1024;
        await using var database = Open(await DatabaseAsync());
        EfConversationTranscript<DemoContext> Transcript(IDbContextFactory<DemoContext> contexts) =>
            configured is { } maxPayloadBytes
                ? new(database, contexts, "demo", "document", maxPayloadBytes)
                : new(database, contexts, "demo", "document");
        var transcript = Transcript(database.Contexts);
        using var within = Checkpoint(budget);
        using var beyond = Checkpoint(budget + 1);
        Task<ConversationEntry> Append(
            EfConversationTranscript<DemoContext> store,
            JsonDocument payload
        ) =>
            store.AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                payload.RootElement,
                DateTimeOffset.UtcNow,
                Token
            );

        // An append saves through a context of its own, so a refused one must not ask for one.
        var refused = await Assert.ThrowsAsync<ArgumentException>(() =>
            Append(Transcript(new NoContexts()), beyond)
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var stored = await Append(transcript, within);

        Assert.Equal("payload", refused.ParamName);
        var entry = Assert.Single(await transcript.ReadAsync(cancellationToken: Token));
        Assert.Equal(stored.Id, entry.Id);
        Assert.Equal(within.RootElement.GetRawText(), entry.Payload);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task TranscriptBudget_ZeroOrNegative_IsRejectedNamingItsParameter(int maxBytes)
    {
        await using var database = Open(await DatabaseAsync());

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

    private sealed class NoContexts : IDbContextFactory<DemoContext>
    {
        public DemoContext CreateDbContext() =>
            throw new InvalidOperationException("A refused append created a context.");
    }
}
