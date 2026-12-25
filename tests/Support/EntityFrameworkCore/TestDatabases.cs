using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Tests.Infrastructure;

public sealed class PostgreSqlDatabase : TestDatabase
{
    private readonly PostgreSqlFixture? _postgres;

    public PostgreSqlDatabase(PostgreSqlFixture postgres) => _postgres = postgres;

    private PostgreSqlDatabase() { }

    // The provider and its SQL syntax without a server, for proofs that build models and never
    // connect.
    public static PostgreSqlDatabase ModelOnly { get; } = new();

    public override DatabaseProvider Provider => DatabaseProvider.PostgreSql;

    public override Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) =>
        _postgres?.CreateDatabaseAsync(cancellationToken)
        ?? throw new InvalidOperationException("The model-only harness creates no database.");

    public override DbContextOptionsBuilder Use(
        DbContextOptionsBuilder options,
        string connection
    ) => options.UseNpgsql(connection);

    public override string UnreachableConnection =>
        "Host=localhost;Port=1;Database=unused;Username=unused";

    public override DbConnection Connect(string connection) => new NpgsqlConnection(connection);

    public override string JsonColumnType => "jsonb";

    // Npgsql maps JsonElement to jsonb itself.
    public override PropertyBuilder<JsonElement> MapJson(PropertyBuilder<JsonElement> json) =>
        json.HasColumnType(JsonColumnType);

    public override string Quote(string identifier) => '"' + identifier.Replace("\"", "\"\"") + '"';

    public override string CurrentTimeSql => "clock_timestamp()";

    public override string JsonObjectSql(string name, int value) =>
        $"jsonb_build_object('{name}', {value})";

    public override bool IsUniqueViolation(DbException exception) =>
        exception.SqlState == PostgresErrorCodes.UniqueViolation;

    public override IServiceCollection AddEntityFramework(IServiceCollection services) =>
        services.AddEntityFrameworkNpgsql();

    public override string AddSecondsSql(string column, int seconds) =>
        $"{column} + INTERVAL '{seconds} seconds'";

    public override string JsonIntegerSql(string column, string member) =>
        $"({column} ->> '{member}')::int";

    public override bool IsCheckViolation(DbException exception) =>
        exception.SqlState == PostgresErrorCodes.CheckViolation;

    public override Task WaitForBlockedSessionAsync(
        string connection,
        CancellationToken cancellationToken
    ) => PostgreSqlSessions.WaitForBlockedAsync(connection, cancellationToken: cancellationToken);

    // Lasts until the transaction ends; a timed-out wait fails with lock_not_available (55P03).
    public override string LockWaitSql(int milliseconds) =>
        $"SET LOCAL lock_timeout = '{milliseconds}ms'";

    public override string LockTableSql(string schema, string table) =>
        $"LOCK TABLE {Table(schema, table)} IN ACCESS EXCLUSIVE MODE";

    public override string TextColumnLengthsSql(string schema, IEnumerable<string> tables) => $"""
        SELECT table_name || '.' || column_name || '='
            || coalesce(character_maximum_length::text, '') AS "Value"
        FROM information_schema.columns
        WHERE table_schema = {Literal(schema)}
            AND data_type IN ('character varying', 'text')
            AND table_name IN ({string.Join(", ", tables.Select(Literal))})
        """;

    private static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
}

// readCommittedSnapshot: false gives SQL Server's default for a new database, where a read waits
// for a writer's open transaction and one statement reads no snapshot.
public sealed class SqlServerDatabase(SqlServerFixture sqlServer, bool readCommittedSnapshot = true)
    : TestDatabase
{
    public override DatabaseProvider Provider => DatabaseProvider.SqlServer;

    public override Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) =>
        sqlServer.CreateDatabaseAsync(readCommittedSnapshot, cancellationToken);

    public override DbContextOptionsBuilder Use(
        DbContextOptionsBuilder options,
        string connection
    ) => options.UseSqlServer(connection);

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

    public override bool DefaultCollationIgnoresCase => true;

    public override bool ReadsWaitForWriters => !readCommittedSnapshot;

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
