using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.Agents.AI.Workflows;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

// Which checkpoints a removal deletes, which it always keeps, and what a late call finds afterwards.
public abstract class CheckpointRemovalBehaviour(TestDatabase provider)
    : CheckpointRemovalProof(provider)
{
    // The times run across the sessions.
    [Fact]
    public async Task Batches_OverSeveralSessions_DeleteTheOldestFirstAndLeaveTheNewestOfEach()
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
        {
            await WriteAsync(database, "a1", 1, "a");
            await WriteAsync(database, "b1", 2, "b");
            await WriteAsync(database, "a2", 3, "a");
            await WriteAsync(database, "b2", 4, "b");
            await WriteAsync(database, "b3", 5, "b");
            await WriteAsync(database, "a3", 6, "a");
            await WriteAsync(database, "single", 1, "c");
        }

        Assert.Equal(3, await RemoveAndCommitAsync(connection, before: 50, batchSize: 3));
        Assert.Equal(["a3", "b2", "b3", "single"], await RemainingAsync(connection));
        Assert.Equal(1, await RemoveAndCommitAsync(connection, before: 50, batchSize: 3));
        Assert.Equal(0, await RemoveAndCommitAsync(connection, before: 50, batchSize: 3));
        Assert.Equal(["a3", "b3", "single"], await RemainingAsync(connection));
    }

    // A checkpoint must be past the cutoff and outside the newest ones. One at the cutoff stays.
    [Theory]
    [InlineData(3, 1, "3,4,5")]
    [InlineData(50, 1, "5")]
    [InlineData(50, 2, "4,5")]
    [InlineData(3, 4, "2,3,4,5")]
    [InlineData(50, 5, "1,2,3,4,5")]
    [InlineData(50, int.MaxValue, "1,2,3,4,5")]
    public async Task Checkpoint_PastTheCutoffAndOutsideTheNewest_IsTheOnlyOneDeleted(
        int before,
        int keepNewest,
        string left
    )
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
            for (int i = 1; i <= 5; i++)
                await WriteAsync(database, $"{i}", i);

        await RemoveAndCommitAsync(connection, before, keepNewest);

        Assert.Equal(left.Split(','), await RemainingAsync(connection));
    }

    // Two hosts whose clocks differ: the last checkpoint has the earliest time.
    [Fact]
    public async Task Newest_WithTimesAgainstTheSequence_IsTheHighestSequenceAndTheNextOneFollowsIt()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await WriteAsync(database, "first", 2);
        await WriteAsync(database, "second", 3);
        await WriteAsync(database, "last", 1);

        Assert.Equal(2, await RemoveAndCommitAsync(connection, before: 50));
        await WriteAsync(database, "next", 4);

        Assert.Equal(["last", "next"], await RemainingAsync(connection));
        Assert.Equal(4, await database.Set<AgentCheckpoint>().MaxAsync(x => x.Sequence, Token));
    }

    [Fact]
    public async Task NamedCheckpoints_OlderThanTheNewestAndTheCutoff_Stay()
    {
        var connection = await DatabaseAsync();
        CheckpointInfo first;
        CheckpointInfo third;
        await using (var database = Open(connection))
        {
            first = await WriteAsync(database, "first", 1);
            await WriteAsync(database, "second", 2);
            third = await WriteAsync(database, "third", 3);
            await WriteAsync(database, "fourth", 4);
        }

        Assert.Equal(1, await RemoveAndCommitAsync(connection, 50, current: [first, third]));

        Assert.Equal(["first", "third", "fourth"], await RemainingAsync(connection));
    }

    [Fact]
    public async Task Removal_BesideOtherConversationsAndPartitions_LeavesTheirCheckpoints()
    {
        var connection = await DatabaseAsync();
        foreach (string partition in new[] { "demo", "foreign" })
        {
            await using var database = Open(connection, partition);
            foreach (string conversation in new[] { "document", "other" })
            {
                await WriteAsync(database, "first", 1, conversation: conversation);
                await WriteAsync(database, "second", 2, conversation: conversation);
            }
        }

        Assert.Equal(1, await RemoveAndCommitAsync(connection, before: 50));

        Assert.Equal(["second"], await RemainingAsync(connection));
        Assert.Equal(["first", "second"], await RemainingAsync(connection, "other"));
        Assert.Equal(["first", "second"], await RemainingAsync(connection, partition: "foreign"));
    }

    [Fact]
    public async Task Removal_RolledBackByTheCaller_LeavesEveryCheckpoint()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        await WriteAsync(database, "first", 1);
        await WriteAsync(database, "second", 2);
        await using (var transaction = await database.Database.BeginTransactionAsync(Token))
        {
            Assert.Equal(1, await RemoveAsync(database, before: 50));
            await transaction.RollbackAsync(Token);
        }

        Assert.Equal(["first", "second"], await RemainingAsync(connection));
    }

    [Fact]
    public async Task LargestBatch_OfManyOldCheckpoints_IsDeletedInOneCall()
    {
        var connection = await DatabaseAsync();
        await using (var database = Open(connection))
        {
            database.AddRange(
                Enumerable
                    .Range(1, 1002)
                    .Select(i => new AgentCheckpoint
                    {
                        PartitionKey = "demo",
                        ConversationKey = "document",
                        SessionId = "session",
                        CheckpointId = Guid.NewGuid().ToString("N"),
                        Sequence = i,
                        Payload = $"{i}",
                        RecordedAt = Minute(i),
                    })
            );
            await database.SaveChangesAsync(Token);
        }

        Assert.Equal(1000, await RemoveAndCommitAsync(connection, before: 5000));
        Assert.Equal(["1001", "1002"], await RemainingAsync(connection));
    }

    // The checkpoint after the removed one keeps its parent's ID, and can itself be read and continued.
    [Fact]
    public async Task LateCall_ForARemovedCheckpoint_FindsNoneWhileItsSuccessorGoesOn()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        var removed = await WriteAsync(database, "removed", 1);
        var left = await WriteAsync(database, "left", 2, parent: removed);
        Assert.Equal(1, await RemoveAndCommitAsync(connection, before: 50, current: left));
        var store = Checkpoints(database, Token);

        await Assert.ThrowsAsync<KeyNotFoundException>(async () =>
            await store.RetrieveCheckpointAsync("session", removed)
        );
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            WriteAsync(database, "late", 3, parent: removed)
        );

        Assert.Equal("left", (await store.RetrieveCheckpointAsync("session", left)).GetString());
        Assert.Equal(left, Assert.Single(await store.RetrieveIndexAsync("session", removed)));
        await WriteAsync(database, "next", 3, parent: left);
        Assert.Equal(["left", "next"], await RemainingAsync(connection));
    }
}
