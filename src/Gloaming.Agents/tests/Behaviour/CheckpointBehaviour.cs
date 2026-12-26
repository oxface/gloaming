using System.Data.Common;
using System.Text.Json;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Agents.Behaviour;

// What the checkpoint store admits, keeps and finds.
public abstract class CheckpointBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    [Fact]
    public async Task Checkpoint_NestedBeyondTheReaderDepth_IsRejectedWithoutTracking()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        using var value = JsonDocument.Parse(
            new string('[', 65) + new string(']', 65),
            new JsonDocumentOptions { MaxDepth = 128 }
        );

        await Assert.ThrowsAnyAsync<JsonException>(async () =>
            await store.CreateCheckpointAsync("session", value.RootElement)
        );

        Assert.Empty(database.ChangeTracker.Entries<AgentCheckpoint>());
        Assert.Empty(await database.Set<AgentCheckpoint>().ToArrayAsync(Token));
    }

    [Fact]
    public async Task Checkpoint_AtTheReaderDepthLimit_RoundTripsThroughAFreshContext()
    {
        var connection = await DatabaseAsync();
        using var value = JsonDocument.Parse(new string('[', 64) + new string(']', 64));
        CheckpointInfo key;
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            key = await new EfCheckpointStore<DemoContext>(
                database,
                database.Contexts,
                "demo",
                "document",
                cancellationToken: Token
            ).CreateCheckpointAsync("session", value.RootElement);
            await transaction.CommitAsync(Token);
        }

        await using var fresh = Open(connection);
        var restored = await new EfCheckpointStore<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        ).RetrieveCheckpointAsync("session", key);
        Assert.Equal(value.RootElement.GetRawText(), restored.GetRawText());
    }

    [Fact]
    public async Task StoredCheckpoints_ReadByAFreshContext_KeepOrderParentAndPayloadAndStayInScope()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        using var value = JsonDocument.Parse(
            "{\"z\":1,\"nested\":{\"$type\":\"opaque\",\"a\":2},\"a\":3}"
        );
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var first = await store.CreateCheckpointAsync("session", value.RootElement);
        var second = await store.CreateCheckpointAsync("session", value.RootElement, first);
        var third = await store.CreateCheckpointAsync("session", value.RootElement, first);
        await transaction.CommitAsync(Token);
        await using var fresh = Open(connection);
        var reader = new EfCheckpointStore<DemoContext>(
            fresh,
            fresh.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        Assert.Equal(
            new[] { first.CheckpointId, second.CheckpointId, third.CheckpointId },
            (await reader.RetrieveIndexAsync("session")).Select(x => x.CheckpointId)
        );
        Assert.Equal(
            new[] { second.CheckpointId, third.CheckpointId },
            (await reader.RetrieveIndexAsync("session", first)).Select(x => x.CheckpointId)
        );
        Assert.Equal(
            value.RootElement.GetRawText(),
            (await reader.RetrieveCheckpointAsync("session", first)).GetRawText()
        );
        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await reader.RetrieveCheckpointAsync("other-session", first)
        );
        foreach (var scope in new[] { ("other", "document"), ("demo", "other") })
        {
            var foreign = new EfCheckpointStore<DemoContext>(
                fresh,
                fresh.Contexts,
                scope.Item1,
                scope.Item2,
                cancellationToken: Token
            );
            Assert.Empty(await foreign.RetrieveIndexAsync("session"));
            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
                await foreign.RetrieveCheckpointAsync("session", first)
            );
        }
    }

    [Fact]
    public async Task CheckpointCreate_WithAParent_AsksWhetherItExistsAndReadsNoPayload()
    {
        var connection = await DatabaseAsync();
        var commands = new RecordedCommands();
        await using var database = new DemoContext(Options(connection, commands));
        var store = new EfCheckpointStore<DemoContext>(
            database,
            database.Contexts,
            "demo",
            "document",
            cancellationToken: Token
        );
        var value = JsonSerializer.SerializeToElement("value");
        var parent = await store.CreateCheckpointAsync("session", value);
        commands.Texts.Clear();

        await store.CreateCheckpointAsync("session", value, parent);

        var queries = commands
            .Texts.Where(x => x.StartsWith("SELECT", StringComparison.Ordinal))
            .ToArray();
        Assert.Contains(queries, x => x.Contains("EXISTS", StringComparison.Ordinal));
        Assert.DoesNotContain(queries, x => x.Contains("payload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CheckpointParent_NotStoredInThisSessionAndScope_IsRefusedAndStoresNothing()
    {
        await using var database = Open(await DatabaseAsync());
        EfCheckpointStore<DemoContext> Store(string conversation) =>
            new(database, database.Contexts, "demo", conversation, cancellationToken: Token);
        var store = Store("document");
        var value = JsonSerializer.SerializeToElement("value");
        var elsewhere = await Store("other").CreateCheckpointAsync("session", value);
        var other = await store.CreateCheckpointAsync("other-session", value);

        foreach (
            var parent in new[]
            {
                new CheckpointInfo("session", "unknown"),
                elsewhere,
                other,
                new CheckpointInfo("session", other.CheckpointId),
            }
        )
            await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
                await store.CreateCheckpointAsync("session", value, parent)
            );

        Assert.Empty(await store.RetrieveIndexAsync("session"));
    }

    private sealed class RecordedCommands : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Texts.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
