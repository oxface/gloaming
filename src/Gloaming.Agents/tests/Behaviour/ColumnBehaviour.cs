using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Agents.Behaviour;

// Grants, row security policies and reports written by hand quote these names. Each test compares
// every column of the model and of the created table, so a property added without a name fails it.
public abstract class ColumnBehaviour(TestDatabase provider) : PersistenceProof(provider)
{
    [Fact]
    public Task ConfigureAgentHistory_ModelAndCreatedTable_NameEveryColumnInSnakeCase() =>
        AssertColumnNamesAsync<AgentHistorySnapshot>(
            "agent_key",
            "conversation_key",
            "id",
            "messages",
            "parent_id",
            "partition_key",
            "recorded_at",
            "session_key"
        );

    [Fact]
    public Task ConfigureAgentCheckpoints_ModelAndCreatedTable_NameEveryColumnInSnakeCase() =>
        AssertColumnNamesAsync<AgentCheckpoint>(
            "checkpoint_id",
            "conversation_key",
            "parent_id",
            "partition_key",
            "payload",
            "recorded_at",
            "sequence",
            "session_id"
        );

    [Fact]
    public Task ConfigureConversationTranscript_ModelAndCreatedTable_NameEveryColumnInSnakeCase() =>
        AssertColumnNamesAsync<ConversationEntry>(
            "conversation_key",
            "id",
            "occurred_at",
            "partition_key",
            "payload",
            "schema_version",
            "sequence",
            "type"
        );

    [Fact]
    public Task ConfigureConversationHeads_ModelAndCreatedTable_NameEveryColumnInSnakeCase() =>
        AssertColumnNamesAsync<ConversationHead>(
            "conversation_key",
            "last_sequence",
            "partition_key"
        );

    private async Task AssertColumnNamesAsync<TRecord>(params string[] expected)
    {
        await using var database = OpenWithHeads(await DatabaseAsync());
        var entity = database.Model.FindEntityType(typeof(TRecord))!;
        Assert.Equal(
            expected,
            entity
                .GetProperties()
                .Select(property => property.GetColumnName())
                .Order(StringComparer.Ordinal)
        );

        // The helper drops the schema on SQLite, which has none.
        string table = database
            .GetService<ISqlGenerationHelper>()
            .DelimitIdentifier(entity.GetTableName()!, entity.GetSchema());
        await database.Database.OpenConnectionAsync(Token);
        await using var command = database.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT * FROM " + table;
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.Equal(
            expected,
            Enumerable
                .Range(0, reader.FieldCount)
                .Select(reader.GetName)
                .Order(StringComparer.Ordinal)
        );
    }
}
