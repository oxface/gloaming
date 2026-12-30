using System.Data.Common;
using System.Text;
using Gloaming.CommandReceipts.EntityFrameworkCore.SqlServer;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// The names that the store's DDL text gives its key and check. A migration that changes one of them
// drops it by its name, so a name stays when a later version changes what it stands for.
public sealed class ConstraintNameTests(SqlServerFixture sqlServer)
{
    // A table name that SQL Server admits, written to close a bracket early and then to create a
    // table of its own.
    private const string Hostile =
        "x] CHECK (1=1)); IF OBJECT_ID('made_by_the_name') IS NULL CREATE TABLE made_by_the_name (a int, --";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Constraints_OfATableFromTheText_HaveNamesThatHoldTheTables()
    {
        await using var connection = await DatabaseAsync();

        await ExecuteAsync(
            connection,
            new SqlServerCommandReceipts("dbo", "work").CreateTableSql()
        );

        Assert.Equal(
            ["ck_work_format_version", "df_work_retained_at", "pk_work"],
            await NamesAsync(connection)
        );
    }

    // SQL Server keeps constraint names unique in a schema and at most 128 UTF-16 code units long.
    // A migration file is UTF-8, which has no form for half of a surrogate pair.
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
            [
                "ck_work)_format_version",
                "ck_work_format_version",
                "df_work)_retained_at",
                "df_work_retained_at",
                "pk_work",
                "pk_work)",
            ],
            await NamesAsync(connection)
        );
    }

    // The DDL text and the migration write the name into the names of the key, the check
    // and the default.
    [Fact]
    public async Task TableName_WrittenToRunAsSql_StaysAName()
    {
        await using var connection = await DatabaseAsync();
        var store = new SqlServerCommandReceipts("dbo", Hostile);

        await ExecuteAsync(connection, store.CreateTableSql());

        Assert.Equal([Hostile], await TablesAsync(connection));
        await store.VerifyTableAsync(connection, Token);
        await ExecuteAsync(
            connection,
            $"DROP TABLE [dbo].[{Hostile.Replace("]", "]]", StringComparison.Ordinal)}]"
        );

        await MigrateAsync(connection);

        Assert.Equal([Hostile], await TablesAsync(connection));
        await store.VerifyTableAsync(connection, Token);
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
            UNION ALL SELECT name FROM sys.default_constraints WHERE is_system_named = 0
            """;
        await using var reader = await command.ExecuteReaderAsync(Token);
        var names = new List<string>();
        while (await reader.ReadAsync(Token))
            names.Add(reader.GetString(0));

        return [.. names.Order(StringComparer.Ordinal)];
    }

    // What `dotnet ef migrations add` would write for a context that had no table yet.
    private static async Task MigrateAsync(SqlConnection connection)
    {
        using var context = new HostileContext(connection);
        var model = context.GetService<IDesignTimeModel>().Model;
        var operations = context
            .GetService<IMigrationsModelDiffer>()
            .GetDifferences(null, model.GetRelationalModel());

        foreach (
            var step in context.GetService<IMigrationsSqlGenerator>().Generate(operations, model)
        )
            await ExecuteAsync(connection, step.CommandText);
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

    private sealed class HostileContext(SqlConnection connection) : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
            optionsBuilder.UseSqlServer(connection);

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.ConfigureSqlServerCommandReceiptTable("dbo", Hostile);
    }
}
