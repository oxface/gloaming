using System.Data.Common;
using System.Text;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// The names that the store's DDL text gives its key and check. A migration that changes one of them
// drops it by its name, so a name stays when a later version changes what it stands for.
public sealed class ConstraintNameTests(SqlServerFixture sqlServer)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Constraints_OfATableFromTheText_HaveNamesThatHoldTheTables()
    {
        await using var connection = await DatabaseAsync();

        await ExecuteAsync(
            connection,
            new SqlServerCommandReceipts("dbo", "work").CreateTableSql()
        );

        Assert.Equal(["ck_work_format_version", "pk_work"], await NamesAsync(connection));
    }

    // SQL Server keeps constraint names unique in a schema and at most 128 characters long. A
    // migration file is UTF-8, which has no form for half of a surrogate pair.
    [Fact]
    public async Task TableNames_AtTheIdentifierLimitInOneSchema_GiveConstraintsOfWholeCharacters()
    {
        await using var connection = await DatabaseAsync();
        var utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        string characters = string.Concat(Enumerable.Repeat("😀", 63));

        // Both cuts fall inside a pair in one of the two names.
        foreach (string table in new[] { "a" + characters + "z", characters + "zz" })
        {
            var store = new SqlServerCommandReceipts("dbo", table);
            string sql = store.CreateTableSql();
            Assert.NotEqual(0, utf8.GetByteCount(sql));

            await ExecuteAsync(connection, sql);

            await store.VerifyTableAsync(connection, Token);
        }
    }

    // SQL Server allows both tables in one schema, so their constraints need two names as well.
    [Fact]
    public async Task TableNames_ThatDifferOnlyByABracket_GiveDistinctConstraints()
    {
        await using var connection = await DatabaseAsync();

        foreach (string table in new[] { "work", "work]" })
        {
            var store = new SqlServerCommandReceipts("dbo", table);
            await ExecuteAsync(connection, store.CreateTableSql());

            await store.VerifyTableAsync(connection, Token);
        }

        Assert.Equal(
            ["ck_work)_format_version", "ck_work_format_version", "pk_work", "pk_work)"],
            await NamesAsync(connection)
        );
    }

    // The verification creates a temporary table from the text, and a contained database refuses a
    // named constraint there.
    [Fact]
    public async Task LiveTable_InAContainedDatabase_PassesVerification()
    {
        await using var connection = await DatabaseAsync("CONTAINMENT = PARTIAL");
        var store = new SqlServerCommandReceipts("dbo", "work");
        await ExecuteAsync(connection, store.CreateTableSql());

        await store.VerifyTableAsync(connection, Token);
    }

    private async Task<SqlConnection> DatabaseAsync(string options = "")
    {
        var connection = new SqlConnection(await sqlServer.CreateDatabaseAsync(options, Token));
        await connection.OpenAsync(Token);
        return connection;
    }

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    // Those that the text named, and not the server.
    private static async Task<string[]> NamesAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name FROM sys.key_constraints WHERE is_system_named = 0
            UNION ALL SELECT name FROM sys.check_constraints WHERE is_system_named = 0
            """;
        await using var reader = await command.ExecuteReaderAsync(Token);
        var names = new List<string>();
        while (await reader.ReadAsync(Token))
            names.Add(reader.GetString(0));

        return [.. names.Order(StringComparer.Ordinal)];
    }
}
