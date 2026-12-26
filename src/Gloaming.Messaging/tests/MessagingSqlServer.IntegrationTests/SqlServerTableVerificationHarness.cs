using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// SQL Server's part of the table verification cases.
internal sealed partial class SqlServerTableVerificationHarness(
    string connectionString,
    SqlConnection connection
) : TableVerificationHarness
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal sealed record RuntimeUser(string Name, SqlConnection Connection) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    public override DbConnection Connection => connection;

    public override async Task<DbConnection> OpenAsync()
    {
        var opened = new SqlConnection(connectionString);
        await opened.OpenAsync(Token);
        return opened;
    }

    public override IReadOnlyList<VerifiedDdl> Texts => Ddl;

    public override string BeginSql => "BEGIN TRANSACTION";

    public static IReadOnlyList<VerifiedDdl> Ddl { get; } =
    [
        VerifiedDdl.One(
            "outbox",
            SqlServerMessagingSchema.CreateOutboxTableSql,
            SqlServerMessagingSchema.VerifyOutboxTableAsync
        ),
        VerifiedDdl.One(
            "inbox",
            SqlServerMessagingSchema.CreateInboxTableSql,
            SqlServerMessagingSchema.VerifyInboxTableAsync
        ),
        VerifiedDdl.One(
            "workflows",
            SqlServerMessagingSchema.CreateWorkflowTableSql,
            SqlServerMessagingSchema.VerifyWorkflowTableAsync
        ),
    ];

    public override IReadOnlyList<string> AcceptedColumns { get; } =
    [
        "note nvarchar(50) NULL",
        "region nvarchar(10) NOT NULL DEFAULT 'eu'",
        "row_version rowversion",
        "position bigint IDENTITY",
        "doubled AS 2 PERSISTED NOT NULL",
    ];

    public override string TemporaryTablesSql =>
        "SELECT CASE WHEN OBJECT_ID('tempdb..#gloaming_expected_table') IS NULL THEN 0 ELSE 1 END";

    public static async Task<SqlServerTableVerificationHarness> CreateAsync(
        SqlServerFixture sqlServer,
        string? databaseOptions = null
    )
    {
        string connectionString = databaseOptions is null
            ? await sqlServer.CreateDatabaseAsync(Token)
            : await sqlServer.CreateDatabaseAsync(databaseOptions, Token);
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(Token);
        var harness = new SqlServerTableVerificationHarness(connectionString, connection);
        // The scenarios create hundreds of tables, and none has to survive a power failure.
        await harness.ExecuteAsync("ALTER DATABASE CURRENT SET DELAYED_DURABILITY = FORCED");
        return harness;
    }

    // Those that the text named, and not the server.
    public async Task<string[]> ConstraintNamesAsync()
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

    // A login of its own, with these grants on every table and nothing else.
    public async Task<RuntimeUser> RuntimeUserAsync(string? grants)
    {
        string name = "runtime_" + Guid.NewGuid().ToString("N");
        const string password = "Table-proof-1";
        await ExecuteAsync(
            $"CREATE LOGIN [{name}] WITH PASSWORD = '{password}'; CREATE USER [{name}] FOR LOGIN [{name}];"
                + (grants is null ? "" : $"GRANT {grants} ON SCHEMA::dbo TO [{name}];")
        );
        var runtime = new SqlConnection(
            new SqlConnectionStringBuilder(connectionString)
            {
                UserID = name,
                Password = password,
            }.ConnectionString
        );
        await runtime.OpenAsync(Token);
        return new(name, runtime);
    }

    public override IReadOnlyList<string> AcceptedStatements(string quotedTable) =>
        [
            $"CREATE INDEX own ON {quotedTable} (note);",
            $"ALTER TABLE {quotedTable} ADD CHECK (note <> '');",
        ];

    public override IEnumerable<string> OtherTypes(string definition) =>
        Others
            .Where(other => definition.StartsWith(other.Type, StringComparison.Ordinal))
            .Select(other => other.Other + definition[other.Type.Length..]);

    public override string? OtherCollation(string definition) =>
        Collation().IsMatch(definition) ? Collation().Replace(definition, "")
        : definition.StartsWith("nvarchar", StringComparison.Ordinal)
            ? Regex.Replace(definition, @"^nvarchar\(\w+\)", "$0 COLLATE Latin1_General_100_BIN2")
        : null;

    protected override StorageTable Table(int number) => new("dbo", $"verified]{number}");

    public override ValueTask DisposeAsync() => connection.DisposeAsync();

    private static (string Type, string Other)[] Others { get; } =
    [
        ("uniqueidentifier", "nvarchar(36)"),
        ("nvarchar(max)", "nvarchar(4000)"),
        ("nvarchar(256)", "nvarchar(255)"),
        ("nvarchar(256)", "varchar(256)"),
        ("nvarchar(128)", "nvarchar(127)"),
        ("int", "bigint"),
        ("bigint", "int"),
        ("datetimeoffset(7)", "datetimeoffset(3)"),
    ];

    [GeneratedRegex(@" COLLATE \w+")]
    private static partial Regex Collation();
}
