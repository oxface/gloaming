using System.Data.Common;
using Gloaming.Messaging.MappingBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The names that the DDL text gives its constraints. A migration that changes one of them drops it
// by its name, so a name stays when a later version changes what it stands for.
public sealed class ConstraintNameTests(SqlServerFixture sqlServer)
{
    // A table name that SQL Server admits, written to close a bracket early and then to create a
    // table of its own.
    private const string Hostile =
        "x] CHECK (1=1)); IF OBJECT_ID('made_by_the_name') IS NULL CREATE TABLE made_by_the_name (a int, --";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The DDL text writes the name into the names of its constraints, and EF writes the name of a
    // default into its SQL as it is.
    [Fact]
    public async Task TableName_WrittenToRunAsSql_StaysAName()
    {
        string connectionString = await sqlServer.CreateDatabaseAsync("", Token);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Token);
        var table = new StorageTable("dbo", Hostile);
        var second = new StorageTable("dbo", "parts");
        string drop =
            $"DROP TABLE IF EXISTS dbo.parts, [dbo].[{Hostile.Replace("]", "]]", StringComparison.Ordinal)}]";

        // The workflow table first: where a bracket closes early, its text runs to the end and
        // creates the other table, while a text with named defaults stops with an error.
        foreach (
            var ddl in new SqlServerMappedTableHarness(sqlServer).Tables.OrderByDescending(ddl =>
                ddl.Role == MappedDdl.Workflows
            )
        )
        {
            await ExecuteAsync(connection, ddl.Text(table, second));

            Assert.Equal(Tables(ddl), await TablesAsync(connection));
            await ddl.Verify(connection, table, second, Token);
            await ExecuteAsync(connection, drop);

            await MigrateAsync(connection, connectionString, model =>
                ddl.Map(model, table, second)
            );

            Assert.Equal(Tables(ddl), await TablesAsync(connection));
            await ddl.Verify(connection, table, second, Token);
            await ExecuteAsync(connection, drop);
        }

        static string[] Tables(MappedDdl ddl) =>
            ddl.Role == MappedDdl.Contributions ? ["parts", Hostile] : [Hostile];
    }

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

    // What `dotnet ef migrations add` would write for a context that had no table yet.
    private static async Task MigrateAsync(
        DbConnection connection,
        string connectionString,
        Action<ModelBuilder> map
    )
    {
        using var context = MappingContext.Create(
            options => options.UseSqlServer(connectionString),
            map
        );
        var model = context.GetService<IDesignTimeModel>().Model;
        var operations = context
            .GetService<IMigrationsModelDiffer>()
            .GetDifferences(null, model.GetRelationalModel());

        foreach (
            var step in context.GetService<IMigrationsSqlGenerator>().Generate(operations, model)
        )
            await ExecuteAsync(connection, step.CommandText);
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private static async Task<string[]> TablesAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sys.tables";
        await using var reader = await command.ExecuteReaderAsync(Token);
        var names = new List<string>();
        while (await reader.ReadAsync(Token))
            names.Add(reader.GetString(0));

        return [.. names.Order(StringComparer.Ordinal)];
    }
}
