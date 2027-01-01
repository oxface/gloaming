using System.Text.Json;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

// Which entries a removal deletes, and which it always keeps.
public abstract class TranscriptRemovalBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // The times are given in minutes. They run across the conversations and once against the sequence.
    [Fact]
    public async Task Batches_OverSeveralConversations_DeleteTheOldestEntriesFirstUntilNoneIsLeft()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(
            connection,
            Entry("a", 1, 1),
            Entry("b", 1, 2),
            Entry("c", 1, 3),
            Entry("c", 2, 5),
            Entry("a", 2, 4),
            Entry("b", 3, 6),
            Entry("b", 2, 7),
            Entry("a", 3, 100),
            Entry("b", 4, 100),
            Entry("c", 3, 100)
        );

        Assert.Equal(3, await RemoveAsync(connection, Minute(50), 3));
        Assert.Equal(["a2", "a3", "b2", "b3", "b4", "c2", "c3"], await RemainingAsync(connection));
        Assert.Equal(3, await RemoveAsync(connection, Minute(50), 3));
        Assert.Equal(["a3", "b2", "b4", "c3"], await RemainingAsync(connection));
        Assert.Equal(1, await RemoveAsync(connection, Minute(50), 3));
        Assert.Equal(0, await RemoveAsync(connection, Minute(50), 3));
        Assert.Equal(["a3", "b4", "c3"], await RemainingAsync(connection));
    }

    // The key order of the conversations is not the order of the sequences.
    [Fact]
    public async Task Batch_OfEntriesWithOneTime_DeletesTheLowestSequencesFirst()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(
            connection,
            Entry("a", 5, 1),
            Entry("a", 3, 1),
            Entry("a", 4, 1),
            Entry("b", 2, 1),
            Entry("b", 1, 1),
            Entry("b", 6, 1)
        );

        Assert.Equal(3, await RemoveAsync(connection, Minute(2), 3));

        Assert.Equal(["a4", "a5", "b6"], await RemainingAsync(connection));
    }

    // Text drops the trailing zeros of a fraction, so the stored lengths differ. Each time is once the
    // cutoff, which is given in another offset.
    [Fact]
    public async Task Cutoff_AtEachStoredTime_DeletesExactlyTheEntriesBeforeIt()
    {
        int[] microseconds =
        [
            -1_000_000,
            -1,
            0,
            1,
            10,
            99_999,
            100_000,
            490_000,
            499_999,
            500_000,
            500_001,
            510_000,
            999_999,
            1_000_000,
            10_000_000,
        ];
        var connection = await DatabaseAsync();
        await StoreAsync(
            connection,
            [
                .. microseconds.Select((x, i) => ("a", i + 1L, Start.AddMicroseconds(x))),
                Entry("a", 100, 100),
            ]
        );
        await using var database = OpenWithHeads(connection);

        for (int i = 0; i < microseconds.Length; i++)
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            var cutoff = Start.AddMicroseconds(microseconds[i]);
            int deleted = await ConversationTranscriptRetention.DeleteBatchAsync(
                database,
                "demo",
                cutoff.ToOffset(TimeSpan.FromHours(i % 2 == 0 ? 3 : -11)),
                1000,
                Token
            );

            long[] left =
            [
                .. Enumerable.Range(i + 1, microseconds.Length - i).Select(x => (long)x),
                100,
            ];
            Assert.Equal(i, deleted);
            Assert.Equal(
                left,
                await database
                    .Set<ConversationEntry>()
                    .OrderBy(x => x.Sequence)
                    .Select(x => x.Sequence)
                    .ToArrayAsync(Token)
            );
            await transaction.RollbackAsync(Token);
        }
    }

    [Fact]
    public async Task Removal_BesideAnotherPartitionWithTheSameTimes_LeavesItsEntries()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, Entry("a", 1, 1), Entry("a", 2, 2));
        await StoreAsync(connection, "foreign", Entry("a", 1, 1), Entry("a", 2, 2));

        Assert.Equal(1, await RemoveAsync(connection, Minute(50), 1000));

        Assert.Equal(["a2"], await RemainingAsync(connection));
        Assert.Equal(["a1", "a2"], await RemainingAsync(connection, "foreign"));
    }

    // The time of an entry is the caller's and need not follow the sequence.
    [Theory]
    [InlineData(1, 2, 3)]
    [InlineData(2, 3, 1)]
    public async Task LastEntry_WhenEveryEntryIsOld_StaysAndTheNextAppendFollowsIt(
        int first,
        int second,
        int last
    )
    {
        var connection = await DatabaseAsync();
        await StoreAsync(
            connection,
            Entry("document", 1, first),
            Entry("document", 2, second),
            Entry("document", 3, last),
            Entry("single", 1, 1)
        );

        Assert.Equal(2, await RemoveAsync(connection, Minute(50), 1000));
        Assert.Equal(0, await RemoveAsync(connection, Minute(50), 1000));
        Assert.Equal(["document3", "single1"], await RemainingAsync(connection));

        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var appended = await Transcript(database)
            .AppendAsync(
                Guid.NewGuid(),
                "message",
                1,
                JsonSerializer.SerializeToElement("next"),
                Start,
                Token
            );
        Assert.Equal(4, appended.Sequence);
    }

    [Fact]
    public async Task Removal_RolledBackByTheCaller_LeavesEveryEntry()
    {
        var connection = await DatabaseAsync();
        await StoreAsync(connection, Entry("a", 1, 1), Entry("a", 2, 2));
        await using (var database = OpenWithHeads(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(
                1,
                await ConversationTranscriptRetention.DeleteBatchAsync(
                    database,
                    "demo",
                    Minute(50),
                    1000,
                    Token
                )
            );
            await transaction.RollbackAsync(Token);
        }

        Assert.Equal(["a1", "a2"], await RemainingAsync(connection));
    }

    private static DateTimeOffset Minute(int minute) => Start.AddMinutes(minute);

    private static (string Conversation, long Sequence, DateTimeOffset OccurredAt) Entry(
        string conversation,
        long sequence,
        int minute
    ) => (conversation, sequence, Minute(minute));

    private Task StoreAsync(
        string connection,
        params (string Conversation, long Sequence, DateTimeOffset OccurredAt)[] entries
    ) => StoreAsync(connection, "demo", entries);

    private async Task StoreAsync(
        string connection,
        string partition,
        params (string Conversation, long Sequence, DateTimeOffset OccurredAt)[] entries
    )
    {
        await using var database = Open(connection, partition);
        foreach (var (conversation, sequence, occurredAt) in entries)
            database.Add(
                new ConversationEntry
                {
                    PartitionKey = partition,
                    ConversationKey = conversation,
                    Id = Guid.NewGuid(),
                    Sequence = sequence,
                    Type = "message",
                    SchemaVersion = 1,
                    Payload = "1",
                    OccurredAt = occurredAt,
                }
            );
        await database.SaveChangesAsync(Token);
    }

    private async Task<int> RemoveAsync(string connection, DateTimeOffset before, int batchSize)
    {
        await using var database = OpenWithHeads(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        int deleted = await ConversationTranscriptRetention.DeleteBatchAsync(
            database,
            "demo",
            before,
            batchSize,
            Token
        );
        await transaction.CommitAsync(Token);
        return deleted;
    }

    // Each entry as its conversation and sequence.
    private async Task<string[]> RemainingAsync(string connection, string partition = "demo")
    {
        await using var database = Open(connection);
        return
        [
            .. (
                await database
                    .Set<ConversationEntry>()
                    .Where(x => x.PartitionKey == partition)
                    .Select(x => new { x.ConversationKey, x.Sequence })
                    .ToArrayAsync(Token)
            )
                .Select(x => $"{x.ConversationKey}{x.Sequence}")
                .Order(StringComparer.Ordinal),
        ];
    }
}
