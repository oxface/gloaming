using Microsoft.Data.Sqlite;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// The names that the store's DDL text gives its checks. SQLite reports the name of a check that
// refuses a row, and keeps no list of them.
public sealed class ConstraintNameTests
{
    private const string Id = "0af76519-16cd-43dd-8448-eb211c80319c";

    private static readonly SqliteCommandReceipts Store = new("main", "results");

    [Theory]
    [InlineData(Id, 0, "ck_command_receipt_format_version")]
    [InlineData("0AF76519-16CD-43DD-8448-EB211C80319C", 1, "ck_command_receipt_id_format")]
    public void Row_ThatACheckOfTheTextRefuses_FailsByTheNameOfThatCheck(
        string operationId,
        int formatVersion,
        string name
    )
    {
        using var connection = Create(Store.CreateTableSql());

        var failure = Assert.Throws<SqliteException>(() =>
            Execute(
                connection,
                $"""
                INSERT INTO results (scope_key, operation, operation_id, format_version, input, result)
                VALUES ('tenant', 'publish', '{operationId}', {formatVersion}, 'in', 'out')
                """
            )
        );

        Assert.Contains(
            $"CHECK constraint failed: {name}'",
            failure.Message,
            StringComparison.Ordinal
        );
    }

    private static SqliteConnection Create(string sql)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, sql);
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
