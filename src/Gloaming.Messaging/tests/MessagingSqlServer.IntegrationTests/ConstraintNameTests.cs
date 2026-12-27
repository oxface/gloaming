using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The names that the DDL text gives its constraints. A migration that changes one of them drops it
// by its name, so a name stays when a later version changes what it stands for.
public sealed class ConstraintNameTests(SqlServerFixture sqlServer)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // SQL Server allows both tables in one schema, and keeps the name of a constraint unique there.
    [Fact]
    public async Task TableNames_ThatDifferOnlyByABracket_GiveDistinctConstraints()
    {
        await using var connection = new SqlConnection(
            await sqlServer.CreateDatabaseAsync("", Token)
        );
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();

        foreach (string table in new[] { "work", "work]" })
        {
            command.CommandText = SqlServerMessagingSchema.CreateOutboxTableSql(new("dbo", table));
            await command.ExecuteNonQueryAsync(Token);
        }

        command.CommandText = "SELECT name FROM sys.key_constraints ORDER BY name";
        await using var reader = await command.ExecuteReaderAsync(Token);
        var names = new List<string>();
        while (await reader.ReadAsync(Token))
            names.Add(reader.GetString(0));

        Assert.Equal(["pk_work", "pk_work)"], names.Order(StringComparer.Ordinal));
    }
}
