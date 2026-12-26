using Gloaming.Agents.Behaviour;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Agents.SqlServer.IntegrationTests;

// nvarchar accepts half a surrogate pair, which .NET cannot read as JSON text and reports as
// ArgumentException. SqlClient replaces it in a parameter, so the statement builds it.
public sealed class SqlServerUnreadableStateTests(SqlServerFixture sqlServer)
    : UnreadableStateBehaviour(new SqlServerDatabase(sqlServer))
{
    [Fact]
    public async Task StoredCheckpoint_WithAnUnpairedSurrogate_IsRejectedAsCorruptNamingTheCheckpoint() =>
        Assert.IsAssignableFrom<ArgumentException>(
            await UnreadableCheckpointAsync(database =>
                StoreSurrogateAsync<AgentCheckpoint>(database, "payload")
            )
        );

    [Fact]
    public async Task StoredHistory_WithAnUnpairedSurrogate_IsRejectedAsCorruptNamingTheSnapshot() =>
        Assert.IsAssignableFrom<ArgumentException>(
            await UnreadableHistoryAsync(database =>
                StoreSurrogateAsync<AgentHistorySnapshot>(database, "messages")
            )
        );

    private Task<int> StoreSurrogateAsync<TRow>(DemoContext database, string column)
        where TRow : class
    {
        var row = database.Model.FindEntityType(typeof(TRow))!;
        string update =
            $"UPDATE {Provider.Table(row.GetSchema()!, row.GetTableName()!)} SET {column} = N'[\"' + NCHAR(0xD800) + N'\"]'";
        return database.Database.ExecuteSqlRawAsync(update, Token);
    }
}
