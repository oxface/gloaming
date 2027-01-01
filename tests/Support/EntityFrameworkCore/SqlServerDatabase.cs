using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tests.Infrastructure;

// readCommittedSnapshot: false gives SQL Server's default for a new database, where a read waits
// for a writer's open transaction and one statement reads no snapshot.
public sealed class SqlServerDatabase : TestDatabase
{
    private readonly SqlServerFixture? _sqlServer;
    private readonly bool _readCommittedSnapshot;

    public SqlServerDatabase(SqlServerFixture sqlServer, bool readCommittedSnapshot = true)
    {
        _sqlServer = sqlServer;
        _readCommittedSnapshot = readCommittedSnapshot;
    }

    private SqlServerDatabase() { }

    // The provider and its SQL syntax without a server, for proofs that build models and never
    // connect.
    public static SqlServerDatabase ModelOnly { get; } = new();

    public override DatabaseProvider Provider => DatabaseProvider.SqlServer;

    public override Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) =>
        _sqlServer?.CreateDatabaseAsync(_readCommittedSnapshot, cancellationToken)
        ?? throw new InvalidOperationException("The model-only harness creates no database.");

    public override DbContextOptionsBuilder Use(
        DbContextOptionsBuilder options,
        string connection
    ) => options.UseSqlServer(connection);

    public override DbContextOptionsBuilder UseRetries(
        DbContextOptionsBuilder options,
        string connection,
        int maxRetryCount
    ) => options.UseSqlServer(connection, provider => provider.EnableRetryOnFailure(maxRetryCount));

    // 10054: the server closed the connection.
    public override DbException TransientFailure() =>
        SqlClientCancellation.SqlFailure(10054, 20, "A transport-level error has occurred.");

    public override string UnreachableConnection =>
        "Server=localhost,1;Database=unused;User Id=unused;Password=unused;Connect Timeout=1";

    public override DbConnection Connect(string connection) => new SqlConnection(connection);

    public override string JsonColumnType => "nvarchar(max)";

    public override string Quote(string identifier) => '[' + identifier.Replace("]", "]]") + ']';

    public override string CurrentTimeSql => "SYSDATETIMEOFFSET()";

    public override string JsonObjectSql(string name, int value) =>
        $"JSON_OBJECT('{name}': {value})";

    // 2627: PRIMARY KEY or UNIQUE constraint; 2601: unique index.
    public override bool IsUniqueViolation(DbException exception) =>
        exception is SqlException { Number: 2627 or 2601 };

    public override IServiceCollection AddEntityFramework(IServiceCollection services) =>
        services.AddEntityFrameworkSqlServer();

    public override string AddSecondsSql(string column, int seconds) =>
        $"DATEADD(second, {seconds}, {column})";

    public override string JsonIntegerSql(string column, string member) =>
        $"CAST(JSON_VALUE({column}, '$.{member}') AS int)";

    // 547: a CHECK, FOREIGN KEY or REFERENCE constraint conflict.
    public override bool IsCheckViolation(DbException exception) =>
        exception is SqlException { Number: 547 };

    public override Task WaitForBlockedSessionAsync(
        string connection,
        CancellationToken cancellationToken
    ) => SqlServerSessions.WaitForBlockedAsync(connection, cancellationToken: cancellationToken);

    // Lasts for the session; sp_getapplock then returns -1 when its wait times out.
    public override string LockWaitSql(int milliseconds) => $"SET LOCK_TIMEOUT {milliseconds}";

    public override string LockTableSql(string schema, string table) =>
        $"ALTER TABLE {Table(schema, table)} SET (LOCK_ESCALATION = TABLE)";

    // nvarchar(max) reports a maximum length of -1.
    public override string TextColumnLengthsSql(string schema, IEnumerable<string> tables) => $"""
        SELECT CONCAT(TABLE_NAME, '.', COLUMN_NAME, '=',
            CASE WHEN CHARACTER_MAXIMUM_LENGTH > 0
                THEN CAST(CHARACTER_MAXIMUM_LENGTH AS nvarchar(10)) ELSE '' END) AS [Value]
        FROM INFORMATION_SCHEMA.COLUMNS
        WHERE TABLE_SCHEMA = {Literal(schema)}
            AND DATA_TYPE IN ('nvarchar', 'varchar', 'nchar', 'char')
            AND TABLE_NAME IN ({string.Join(", ", tables.Select(Literal))})
        """;

    private static string Literal(string value) => "N'" + value.Replace("'", "''") + "'";
}
