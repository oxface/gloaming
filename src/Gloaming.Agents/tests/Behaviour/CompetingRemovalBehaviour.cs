using System.Data;
using System.Text.Json;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

// A removal and an append whose transactions are open at the same time. Every entry is old, so only
// the rule for the last one keeps the number that the next append counts from.
public abstract class CompetingRemovalBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    private static readonly DateTimeOffset Old = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removal_BesideAnOpenAppend_KeepsTheEntryThatTheAppendCountedFrom(
        bool appendCommits
    )
    {
        var connection = await ConversationAsync();
        await using var writer = Open(connection);
        await using var writing = await writer.Database.BeginTransactionAsync(Token);
        Assert.Equal(4, await AppendAsync(writer));
        var removal = RemoveAndCommitAsync(connection);
        await MeetAsync(connection, removal);
        if (appendCommits)
            await writing.CommitAsync(Token);
        else
            await writing.RollbackAsync(Token);

        await removal;

        long last = appendCommits ? 4 : 3;
        long[] stored = await SequencesAsync(connection);
        Assert.Equal(last, stored[^1]);
        Assert.DoesNotContain(2, stored);
        Assert.Equal(last + 1, await AppendNextAsync(connection));
    }

    [Fact]
    public async Task Append_BesideAnOpenRemoval_TakesTheNextNumber()
    {
        var connection = await ConversationAsync();
        await using var remover = Open(connection);
        await using var removing = await remover.Database.BeginTransactionAsync(Token);
        Assert.Equal(2, await RemoveAsync(remover));
        var append = AppendNextAsync(connection);
        await MeetAsync(connection, append);
        await removing.CommitAsync(Token);

        Assert.Equal(4, await append);
        long[] stored = [3, 4];
        Assert.Equal(stored, await SequencesAsync(connection));
    }

    // The late append's transaction has read before the entry that it would count from was removed.
    [Fact]
    public async Task Append_InAReadCommittedTransactionOlderThanARemoval_TakesTheNextNumber()
    {
        var connection = await DatabaseAsync();
        await AppendNextAsync(connection);
        await using var late = Open(connection);
        await using var appending = await late.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        Assert.Single(await Transcript(late).ReadAsync(cancellationToken: Token));
        await AppendNextAsync(connection);
        await AppendNextAsync(connection);
        await RemoveAndCommitAsync(connection);

        Assert.Equal(4, await AppendAsync(late));
        await appending.CommitAsync(Token);

        long[] stored = [3, 4];
        Assert.Equal(stored, await SequencesAsync(connection));
    }

    // Returns when the second transaction has met the open first one: here, when it has read past it
    // and committed.
    protected virtual Task MeetAsync(string connection, Task second) => second;

    // It could take an append that rolls back later for the entry after the last committed one.
    [Fact]
    public async Task Removal_ThatWouldReadUncommittedEntries_IsRefusedAndDeletesNothing()
    {
        var connection = await ConversationAsync();
        await using var remover = Open(connection);
        await using var removing = await remover.Database.BeginTransactionAsync(
            IsolationLevel.ReadUncommitted,
            Token
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() => RemoveAsync(remover));

        long[] stored = [1, 2, 3];
        Assert.Equal(stored, await SequencesAsync(connection));
    }

    // Three committed entries.
    private async Task<string> ConversationAsync()
    {
        var connection = await DatabaseAsync();
        for (int i = 0; i < 3; i++)
            await AppendNextAsync(connection);

        return connection;
    }

    private async Task RemoveAndCommitAsync(string connection)
    {
        await using var remover = Open(connection);
        await using var removing = await remover.Database.BeginTransactionAsync(Token);
        await RemoveAsync(remover);
        await removing.CommitAsync(Token);
    }

    private static Task<int> RemoveAsync(DemoContext database) =>
        ConversationTranscriptRetention.DeleteBatchAsync(
            database,
            database.Partition,
            Old.AddDays(1),
            1000,
            Token
        );

    private static async Task<long> AppendAsync(DemoContext database) =>
        (
            await Transcript(database)
                .AppendAsync(
                    Guid.NewGuid(),
                    "message",
                    1,
                    JsonSerializer.SerializeToElement("value"),
                    Old,
                    Token
                )
        ).Sequence;

    private async Task<long> AppendNextAsync(string connection)
    {
        await using var database = Open(connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        long sequence = await AppendAsync(database);
        await transaction.CommitAsync(Token);
        return sequence;
    }

    private async Task<long[]> SequencesAsync(string connection)
    {
        await using var database = Open(connection);
        return await database
            .Set<ConversationEntry>()
            .OrderBy(x => x.Sequence)
            .Select(x => x.Sequence)
            .ToArrayAsync(Token);
    }
}
