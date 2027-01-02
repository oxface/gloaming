using Gloaming.EventSourcing.EntityFrameworkCore.SqlServer;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// The shipped classifier on each error that SQL Server raises for a refused row. The shared event
// store suite passes it for the lost races.
public sealed class SqlServerUniqueViolationsTests(SqlServerFixture sqlServer)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("(1, 2, 2, 2)", 2627, true)] // the primary key
    [InlineData("(2, 1, 2, 2)", 2627, true)] // a unique constraint
    [InlineData("(2, 2, 1, 2)", 2601, true)] // a unique index
    [InlineData("(2, 2, 2, -1)", 547, false)] // a check
    [InlineData("(2, 2, 2, NULL)", 515, false)] // a required column
    public async Task RefusedRow_IsAUniqueViolation_OnlyForAUniqueKey(
        string row,
        int number,
        bool expected
    )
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
        command.CommandText = $"INSERT INTO keys VALUES {row}";

        var failure = await Assert.ThrowsAsync<SqlException>(() =>
            command.ExecuteNonQueryAsync(Token)
        );

        Assert.Equal(number, failure.Number);
        Assert.Equal(expected, new SqlServerUniqueViolations().IsUniqueViolation(failure));
    }

    [Fact]
    public void Exception_OfAnotherDriver_IsNotAUniqueViolation() =>
        Assert.False(
            new SqlServerUniqueViolations().IsUniqueViolation(new Npgsql.NpgsqlException("other"))
        );
}
