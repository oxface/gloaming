using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

// How an append reads and writes the head of its conversation, while no other transaction is open.
public abstract class ConversationHeadBehaviour(TestDatabase provider)
    : TranscriptRemovalProof(provider)
{
    // The upgrade of an application that starts to remove entries: nothing fills the new table.
    [Fact]
    public async Task FirstAppend_ToAConversationStoredWithoutAHead_ContinuesItsNumbering()
    {
        var connection = await DatabaseAsync();
        await AppendNextWithoutHeadsAsync(connection);
        await AppendNextWithoutHeadsAsync(connection);

        Assert.Equal(3, await AppendNextAsync(connection));

        Assert.Equal(3, await HeadAsync(connection));
    }

    [Fact]
    public async Task Append_WithAHeadBehindTheStoredEntries_ContinuesFromTheEntries()
    {
        var connection = await DatabaseAsync();
        await AppendNextAsync(connection);
        await AppendNextWithoutHeadsAsync(connection);
        await AppendNextWithoutHeadsAsync(connection);
        Assert.Equal(1, await HeadAsync(connection));

        Assert.Equal(4, await AppendNextAsync(connection));

        Assert.Equal(4, await HeadAsync(connection));
    }

    [Fact]
    public async Task Append_RolledBackByTheCaller_LeavesTheHeadUnchanged()
    {
        var connection = await DatabaseAsync();
        await AppendNextAsync(connection);
        await using (var database = OpenWithHeads(connection))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            Assert.Equal(2, await AppendAsync(database));
            Assert.Equal(3, await AppendAsync(database));
            await transaction.RollbackAsync(Token);
        }

        Assert.Equal(1, await HeadAsync(connection));
        Assert.Equal(2, await AppendNextAsync(connection));
    }

    [Fact]
    public async Task Append_WithPendingChangesOfTheCaller_SavesOnlyItsEntryAndTheHead()
    {
        var connection = await DatabaseAsync();
        await using var database = OpenWithHeads(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var pending = new DocumentHead();
        var other = new ConversationHead
        {
            PartitionKey = "demo",
            ConversationKey = "another",
            LastSequence = 7,
        };
        database.AddRange(pending, other);

        await AppendAsync(database);
        await AppendAsync(database);

        Assert.Equal(2, database.ChangeTracker.Entries().Count());
        Assert.Equal(EntityState.Added, database.Entry(pending).State);
        Assert.Equal(EntityState.Added, database.Entry(other).State);
        Assert.Equal(0, await database.Set<DocumentHead>().AsNoTracking().CountAsync(Token));
        var head = await database.Set<ConversationHead>().AsNoTracking().SingleAsync(Token);
        Assert.Equal(
            ("demo", "document", 2),
            (head.PartitionKey, head.ConversationKey, head.LastSequence)
        );
    }

    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, 1)]
    public async Task Append_AfterAllEntriesWereDeleted_ContinuesOnlyWhenTheHeadWasKept(
        bool keepsHead,
        long next
    )
    {
        var connection = await DatabaseAsync();
        for (int i = 0; i < 3; i++)
            await AppendNextAsync(connection);

        await using (var database = OpenWithHeads(connection))
        {
            await database.Set<ConversationEntry>().ExecuteDeleteAsync(Token);
            if (!keepsHead)
                await database.Set<ConversationHead>().ExecuteDeleteAsync(Token);
        }

        Assert.Equal(next, await AppendNextAsync(connection));
    }

    // A head that no append has kept up to date would lose the numbers of the entries above it. The
    // README has the application append once more before it deletes the last entry.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Append_AfterAClosingAppendAndTheDeletionOfAllEntries_ContinuesPastEveryUsedNumber(
        bool startsWithAHead
    )
    {
        var connection = await StartedAsync(startsWithAHead);
        await AppendNextWithoutHeadsAsync(connection);
        await AppendNextWithoutHeadsAsync(connection);

        Assert.Equal(4, await AppendNextAsync(connection));
        await using (var database = OpenWithHeads(connection))
            await database.Set<ConversationEntry>().ExecuteDeleteAsync(Token);

        Assert.Equal(5, await AppendNextAsync(connection));
    }

    // One query and one insert, and neither names the heads.
    [Fact]
    public async Task Append_WithoutTheHeadsMapped_SendsTwoCommandsForTheEntriesAlone()
    {
        var connection = await DatabaseAsync();
        await AppendNextWithoutHeadsAsync(connection);
        var commands = new SentCommands();
        await using var database = new DemoContext(Options(connection, commands));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        Assert.Equal(2, await AppendAsync(database));

        Assert.Equal(2, commands.Texts.Count);
        Assert.All(commands.Texts, text =>
        {
            Assert.Contains("conversation_entries", text, StringComparison.Ordinal);
            Assert.DoesNotContain("conversation_heads", text, StringComparison.Ordinal);
        });
    }

    private async Task<long> HeadAsync(string connection)
    {
        await using var database = OpenWithHeads(connection);
        return (
            await database.Set<ConversationHead>().AsNoTracking().SingleAsync(Token)
        ).LastSequence;
    }
}
