using Gloaming.Agents.Behaviour;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.Sqlite.Tests;

public sealed class SqliteConversationHeadTests(SqliteFixture sqlite)
    : ConversationHeadBehaviour(new SqliteDatabase(sqlite))
{
    // No command runs, so the outcome depends on no database.
    [Fact]
    public async Task Removal_WithoutTheHeadsMapped_IsRefusedBeforeAnyCommandAndDeletesNothing()
    {
        var connection = await DatabaseAsync();
        for (int i = 0; i < 3; i++)
            await AppendNextAsync(connection);

        var commands = new SentCommands();
        await using var database = new DemoContext(Options(connection, commands));
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RemoveAsync(database)
        );

        Assert.Empty(commands.Texts);
        Assert.Contains(
            nameof(ConversationTranscriptModelBuilderExtensions.ConfigureConversationHeads),
            refused.Message,
            StringComparison.Ordinal
        );
        await transaction.CommitAsync(Token);
        long[] stored = [1, 2, 3];
        Assert.Equal(stored, await SequencesAsync(connection));
    }
}
