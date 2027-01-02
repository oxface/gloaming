using System.Text.Json;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

// Which history snapshots a removal deletes, which it always keeps, and what a session finds
// afterwards. Times are minutes after the start.
public abstract class HistoryRemovalBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    // The times run across the agents and the sessions, of which two share their key.
    [Fact]
    public async Task Batches_OverSeveralSessions_DeleteTheOldestFirstAndLeaveTheNewestOfEach()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(
            connection,
            Snapshot("a1", 1, "a"),
            Snapshot("b1", 2, "b"),
            Snapshot("a2", 3, "a"),
            Snapshot("b2", 4, "b"),
            Snapshot("b3", 5, "b"),
            Snapshot("a3", 6, "a"),
            Snapshot("other1", 1, "a", agent: "reviewer")
        );

        Assert.Equal(3, await RemoveAsync(connection, before: 50, batchSize: 3));
        Assert.Equal(["a3", "b2", "b3", "other1"], await RemainingAsync(connection));
        Assert.Equal(1, await RemoveAsync(connection, before: 50, batchSize: 3));
        Assert.Equal(0, await RemoveAsync(connection, before: 50, batchSize: 3));
        Assert.Equal(["a3", "b3", "other1"], await RemainingAsync(connection));
    }

    // A snapshot must be past the cutoff and outside the newest ones. One at the cutoff stays.
    [Theory]
    [InlineData(3, 1, "s3,s4,s5")]
    [InlineData(50, 1, "s5")]
    [InlineData(50, 2, "s4,s5")]
    [InlineData(3, 4, "s2,s3,s4,s5")]
    [InlineData(50, 5, "s1,s2,s3,s4,s5")]
    [InlineData(50, int.MaxValue, "s1,s2,s3,s4,s5")]
    public async Task Snapshot_PastTheCutoffAndOutsideTheNewest_IsTheOnlyOneDeleted(
        int before,
        int keepNewest,
        string left
    )
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, [.. Enumerable.Range(1, 5).Select(i => Snapshot($"s{i}", i))]);

        await RemoveAsync(connection, before, keepNewest);

        Assert.Equal(left.Split(','), await RemainingAsync(connection));
    }

    // Nothing says which of them is the newest.
    [Fact]
    public async Task Snapshots_WithTheTimeOfTheLastOneToKeep_AllStay()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(
            connection,
            Snapshot("s1", 1),
            Snapshot("s2", 2),
            Snapshot("s3", 2),
            Snapshot("s4", 2)
        );

        Assert.Equal(1, await RemoveAsync(connection, before: 50));

        Assert.Equal(["s2", "s3", "s4"], await RemainingAsync(connection));
    }

    // SQL Server's default collation finds a snapshot by an ID in another case, so the name counts.
    [Fact]
    public async Task NamedSnapshots_OlderThanTheNewestAndTheCutoff_StayWhateverTheirCase()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, [.. Enumerable.Range(1, 4).Select(i => Snapshot($"s{i}", i))]);

        Assert.Equal(1, await RemoveAsync(connection, before: 50, current: ["s1", "S3"]));

        Assert.Equal(["s1", "s3", "s4"], await RemainingAsync(connection));
    }

    [Fact]
    public async Task Removal_BesideOtherConversationsAndPartitions_LeavesTheirSnapshots()
    {
        var connection = await DatabaseAsync();
        foreach (string partition in new[] { "demo", "foreign" })
        foreach (string conversation in new[] { "document", "other" })
            await StoreAsync(
                connection,
                Snapshot("s1", 1, conversation: conversation, partition: partition),
                Snapshot("s2", 2, conversation: conversation, partition: partition)
            );

        Assert.Equal(1, await RemoveAsync(connection, before: 50));

        Assert.Equal(["s2"], await RemainingAsync(connection));
        Assert.Equal(["s1", "s2"], await RemainingAsync(connection, "other"));
        Assert.Equal(["s1", "s2"], await RemainingAsync(connection, partition: "foreign"));
    }

    [Fact]
    public async Task Removal_RolledBackByTheCaller_LeavesEverySnapshot()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, Snapshot("s1", 1), Snapshot("s2", 2));
        await using (var database = Open(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(1, await DeleteAsync(database, 50, 1, 1000, []));
            await transaction.RollbackAsync(Token);
        }

        Assert.Equal(["s1", "s2"], await RemainingAsync(connection));
    }

    [Fact]
    public async Task LargestBatch_OfManyOldSnapshots_IsDeletedInOneCall()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(
            connection,
            [.. Enumerable.Range(1, 1002).Select(i => Snapshot($"s{i}", i))]
        );

        Assert.Equal(1000, await RemoveAsync(connection, before: 5000));
        Assert.Equal(["s1001", "s1002"], await RemainingAsync(connection));
    }

    // The earlier session is a branch of the later one: both have the same session key.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlierSession_AfterARemoval_RunsOnlyWhenItsSnapshotWasNamed(bool named)
    {
        var connection = await DatabaseAsync();
        var client = new RecordingClient();
        JsonElement earlier;
        JsonElement later;
        await using (var database = Open(connection))
        {
            var agent = Agent(database, client);
            var session = await agent.CreateSessionAsync(Token);
            await agent.RunAsync("original-marker", session, cancellationToken: Token);
            earlier = await agent.SerializeSessionAsync(session, cancellationToken: Token);
            await agent.RunAsync("later-marker", session, cancellationToken: Token);
            later = await agent.SerializeSessionAsync(session, cancellationToken: Token);
        }

        var removal = await RemoveAllOldAsync(
            connection,
            AgentHistoryRetention.ReadSnapshotIds(named ? earlier : later)
        );
        Assert.Equal(named ? 0 : 1, removal);

        int calls = client.Inputs.Count;
        await using var fresh = Open(connection);
        var restored = Agent(fresh, client);
        var run = async (JsonElement state) =>
            await restored.RunAsync(
                "next",
                await restored.DeserializeSessionAsync(state, cancellationToken: Token),
                cancellationToken: Token
            );
        if (named)
        {
            await run(earlier);
            Assert.Contains("original-marker", client.Inputs[^1], StringComparison.Ordinal);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => run(earlier));
            Assert.Equal(calls, client.Inputs.Count);
        }

        // Its parent can be gone: a snapshot is a full copy.
        await run(later);
        Assert.Contains("original-marker", client.Inputs[^1], StringComparison.Ordinal);
        Assert.Contains("later-marker", client.Inputs[^1], StringComparison.Ordinal);
    }

    private static DateTimeOffset Minute(int minute) =>
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minute);

    private static AgentHistorySnapshot Snapshot(
        string id,
        int minute,
        string session = "session",
        string agent = "editor",
        string conversation = "document",
        string partition = "demo"
    ) =>
        new()
        {
            PartitionKey = partition,
            ConversationKey = conversation,
            AgentKey = agent,
            SessionKey = session,
            Id = id,
            Messages = "[]",
            RecordedAt = Minute(minute),
        };

    private async Task StoreAsync(string connection, params AgentHistorySnapshot[] snapshots)
    {
        await using var database = Open(connection, snapshots[0].PartitionKey);
        database.AddRange(snapshots);
        await database.SaveChangesAsync(Token);
    }

    private async Task<int> RemoveAsync(
        string connection,
        int before,
        int keepNewest = 1,
        int batchSize = 1000,
        params string[] current
    )
    {
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        int deleted = await DeleteAsync(database, before, keepNewest, batchSize, current);
        await transaction.CommitAsync(Token);
        return deleted;
    }

    private static Task<int> DeleteAsync(
        DemoContext database,
        int before,
        int keepNewest,
        int batchSize,
        string[] current
    ) =>
        AgentHistoryRetention.DeleteBatchAsync(
            database,
            "demo",
            "document",
            current,
            keepNewest,
            Minute(before),
            batchSize,
            Token
        );

    // With a cutoff after every snapshot that an agent has stored by now.
    private async Task<int> RemoveAllOldAsync(string connection, IReadOnlyList<string> current)
    {
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        int deleted = await AgentHistoryRetention.DeleteBatchAsync(
            database,
            "demo",
            "document",
            current,
            1,
            DateTimeOffset.UtcNow.AddDays(1),
            1000,
            Token
        );
        await transaction.CommitAsync(Token);
        return deleted;
    }

    private async Task<string[]> RemainingAsync(
        string connection,
        string conversation = "document",
        string partition = "demo"
    )
    {
        await using var database = Open(connection, partition);
        return await database
            .Set<AgentHistorySnapshot>()
            .Where(x => x.PartitionKey == partition && x.ConversationKey == conversation)
            .OrderBy(x => x.Id)
            .Select(x => x.Id)
            .ToArrayAsync(Token);
    }
}
