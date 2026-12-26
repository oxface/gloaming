using System.Text.Json;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;

namespace Gloaming.Agents.Tests;

// Each store refuses these payloads before anything opens a database.
public sealed class StorePayloadTests
{
    private const string Unused = "Host=unused;Database=unused;Username=unused";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A string whose bytes are not UTF-8, which the parser accepts.
    private static readonly byte[] InvalidUtf8 = [0x22, 0xC3, 0x28, 0x22];

    [Fact]
    public async Task TranscriptPayload_WithInvalidUtf8_IsRejectedWithJsonException()
    {
        await using var database = DemoContext.Open(Unused);
        using var value = JsonDocument.Parse(InvalidUtf8);
        var transcript = new EfConversationTranscript<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document"
        );

        // Without a transaction, so a payload that passed the check would be refused for that.
        await Assert.ThrowsAsync<JsonException>(() =>
            transcript.AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                value.RootElement,
                DateTimeOffset.UtcNow,
                Token
            )
        );
    }

    [Fact]
    public async Task CheckpointPayload_WithInvalidUtf8_IsRejectedWithJsonException()
    {
        await using var database = DemoContext.Open(Unused);
        using var value = JsonDocument.Parse(InvalidUtf8);
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );

        await Assert.ThrowsAsync<JsonException>(async () =>
            await store.CreateCheckpointAsync("session", value.RootElement)
        );
    }
}
