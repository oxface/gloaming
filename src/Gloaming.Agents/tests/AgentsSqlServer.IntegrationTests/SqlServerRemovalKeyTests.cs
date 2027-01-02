using Gloaming.Agents.Behaviour;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.SqlServer.IntegrationTests;

// SQL Server's default collation ignores case, so a removal takes two conversations whose keys differ
// only so for one.
public sealed class SqlServerRemovalKeyTests(SqlServerFixture sqlServer)
    : CheckpointRemovalProof(new SqlServerDatabase(sqlServer))
{
    [Fact]
    public async Task Removal_WithAConversationKeyOfAnotherCase_DeletesTheRowsOfBoth()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        foreach (var (conversation, session) in new[] { ("document", "a"), ("Document", "b") })
            for (int i = 1; i <= 2; i++)
            {
                await WriteAsync(database, $"{session}{i}", i, session, conversation);
                database.Add(
                    new AgentHistorySnapshot
                    {
                        PartitionKey = "demo",
                        ConversationKey = conversation,
                        AgentKey = "editor",
                        SessionKey = session,
                        Id = $"{session}{i}",
                        Messages = "[]",
                        RecordedAt = Minute(i),
                    }
                );
            }

        await database.SaveChangesAsync(Token);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);

        Assert.Equal(2, await RemoveAsync(database, before: 50));
        Assert.Equal(
            2,
            await AgentHistoryRetention.DeleteBatchAsync(
                database,
                "demo",
                "document",
                [],
                1,
                Minute(50),
                1000,
                Token
            )
        );
    }
}
