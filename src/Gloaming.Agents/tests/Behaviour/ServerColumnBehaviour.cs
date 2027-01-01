using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.Behaviour;

// The lengths of the columns, which SQLite doesn't declare.
public abstract class ServerColumnBehaviour(TestDatabase provider) : ColumnBehaviour(provider)
{
    [Fact]
    public async Task KeyColumns_InTheProviderSchema_CarryTheLimitWhereTheDatabaseDeclaresLength()
    {
        var connection = await DatabaseAsync();
        await using var database = Open(connection);
        string sql = Provider.TextColumnLengthsSql(
            "documents",
            ["agent_history", "agent_checkpoints", "conversation_entries", "conversation_heads"]
        );
        var columns = await database.Database.SqlQueryRaw<string>(sql).ToArrayAsync(Token);
        string[] bounded =
        [
            "agent_checkpoints.checkpoint_id=200",
            "agent_checkpoints.conversation_key=200",
            "agent_checkpoints.parent_id=200",
            "agent_checkpoints.partition_key=200",
            "agent_checkpoints.payload=",
            "agent_checkpoints.session_id=200",
            "agent_history.agent_key=200",
            "agent_history.conversation_key=200",
            "agent_history.id=200",
            "agent_history.messages=",
            "agent_history.parent_id=200",
            "agent_history.partition_key=200",
            "agent_history.session_key=200",
            "conversation_entries.conversation_key=200",
            "conversation_entries.partition_key=200",
            "conversation_entries.payload=",
            "conversation_entries.type=100",
            "conversation_heads.conversation_key=200",
            "conversation_heads.partition_key=200",
        ];

        Assert.Equal(bounded, columns.Order(StringComparer.Ordinal));
    }
}
