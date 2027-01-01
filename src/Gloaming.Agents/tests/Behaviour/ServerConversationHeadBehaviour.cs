using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.Behaviour;

// The round trips of an append. SQLite has none, and EF sends it each statement as a command.
public abstract class ServerConversationHeadBehaviour(TestDatabase provider)
    : ConversationHeadBehaviour(provider)
{
    [Fact]
    public async Task Append_ToAConversationWithAHead_SendsOneQueryAndOneSave()
    {
        var connection = await DatabaseAsync();
        await AppendNextAsync(connection);
        var commands = new SentCommands();
        await using var database = OpenWithHeads(connection, commands);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        Assert.Equal(2, await AppendAsync(database));

        Assert.Equal(2, commands.Texts.Count);
    }
}
