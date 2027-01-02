using Gloaming.EventSourcing.EntityFrameworkCore.SqlServer;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// The shipped classifier on each error that SQL Server raises for a refused row. The shared event
// store suite passes it for the lost races.
public sealed class SqlServerUniqueViolationsTests(SqlServerFixture sqlServer)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RefusedRow_IsAUniqueViolation_OnlyForAUniqueKey()
    {
        string connectionString = await sqlServer.CreateDatabaseAsync(true, Token);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE keys (
                id int NOT NULL PRIMARY KEY,
                constrained int NOT NULL UNIQUE,
                indexed int NOT NULL,
                amount int NOT NULL CHECK (amount > 0));
            CREATE UNIQUE INDEX keys_indexed ON keys (indexed);
            INSERT INTO keys VALUES (1, 1, 1, 1);
            """;
        await command.ExecuteNonQueryAsync(Token);

        await AssertRefusedAsync("the primary key", "(1, 2, 2, 2)", 2627, true);
        await AssertRefusedAsync("a unique constraint", "(2, 1, 2, 2)", 2627, true);
        await AssertRefusedAsync("a unique index", "(2, 2, 1, 2)", 2601, true);
        await AssertRefusedAsync("a check", "(2, 2, 2, -1)", 547, false);
        await AssertRefusedAsync("a required column", "(2, 2, 2, NULL)", 515, false);

        // No refused row is stored, so the cases share one table.
        async Task AssertRefusedAsync(string rule, string row, int number, bool unique)
        {
            command.CommandText = $"INSERT INTO keys VALUES {row}";
            var failure = await Assert.ThrowsAsync<SqlException>(() =>
                command.ExecuteNonQueryAsync(Token)
            );
            bool answer = new SqlServerUniqueViolations().IsUniqueViolation(failure);

            Assert.Equal((rule, number, unique), (rule, failure.Number, answer));
        }
    }
}
