using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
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

    public override string BlockedSessionsSql =>
        "SELECT COUNT(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'";

    // Lasts until the transaction ends; a timed-out wait fails with lock_not_available (55P03).
    public override string LockWaitSql(int milliseconds) =>
        $"SET LOCAL lock_timeout = '{milliseconds}ms'";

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

    public override string BlockedSessionsSql =>
        "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND blocking_session_id <> 0 AND wait_type LIKE 'LCK%'";

    // Lasts for the session; sp_getapplock then returns -1 when its wait times out.
    public override string LockWaitSql(int milliseconds) => $"SET LOCK_TIMEOUT {milliseconds}";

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

public sealed class SqliteDatabase(SqliteFixture sqlite) : TestDatabase
{
    public override DatabaseProvider Provider => DatabaseProvider.Sqlite;

    public override Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) =>
        Task.FromResult(sqlite.CreateDatabase());

    public override DbContextOptionsBuilder Use(
        DbContextOptionsBuilder options,
        string connection
    ) => options.UseSqlite(connection);

    public override string UnreachableConnection =>
        "Data Source=/nonexistent/gloaming/unused.db;Mode=ReadOnly";

    public override DbConnection Connect(string connection) => new SqliteConnection(connection);

    public override string JsonColumnType => "TEXT";

    public override string Quote(string identifier) => '"' + identifier.Replace("\"", "\"\"") + '"';

    public override string Table(string schema, string table) => Quote(table);

    // EF's SQLite provider stores DateTimeOffset as text with up to seven fractional digits.
    public override string CurrentTimeSql => "(strftime('%Y-%m-%d %H:%M:%f', 'now') || '+00:00')";

    public override string JsonObjectSql(string name, int value) =>
        $"json_object('{name}', {value})";

    // SQLite has no ALTER TABLE … ADD CONSTRAINT.
    public override string RejectInsertsSql(string schema, string table, string name) =>
        $"CREATE TRIGGER {Quote(name)} BEFORE INSERT ON {Table(schema, table)} BEGIN SELECT RAISE(ABORT, 'rejected'); END";

    public override string AllowInsertsSql(string schema, string table, string name) =>
        $"DROP TRIGGER {Quote(name)}";

    // SQLITE_CONSTRAINT_PRIMARYKEY (1555) and SQLITE_CONSTRAINT_UNIQUE (2067).
    public override bool IsUniqueViolation(DbException exception) =>
        exception is SqliteException { SqliteExtendedErrorCode: 1555 or 2067 };

    public override IServiceCollection AddEntityFramework(IServiceCollection services) =>
        services.AddEntityFrameworkSqlite();

    // Keeps EF's text form: the date functions return UTC to the millisecond.
    public override string AddSecondsSql(string column, int seconds) =>
        $"(strftime('%Y-%m-%d %H:%M:%f', {column}, '{seconds:+0;-0} seconds') || '+00:00')";

    public override string JsonIntegerSql(string column, string member) =>
        $"json_extract({column}, '$.{member}')";

    // SQLite has no ALTER TABLE … ADD CONSTRAINT; triggers check each new row instead.
    public override string AddCheckSql(
        string schema,
        string table,
        string name,
        Func<string, string> condition
    ) =>
        $"CREATE TRIGGER {Quote(name + "_insert")} BEFORE INSERT ON {Table(schema, table)} WHEN NOT ({condition("NEW.")}) BEGIN SELECT RAISE(ABORT, 'CHECK constraint failed: {name}'); END; "
        + $"CREATE TRIGGER {Quote(name + "_update")} BEFORE UPDATE ON {Table(schema, table)} WHEN NOT ({condition("NEW.")}) BEGIN SELECT RAISE(ABORT, 'CHECK constraint failed: {name}'); END";

    public override string DropCheckSql(string schema, string table, string name) =>
        $"DROP TRIGGER {Quote(name + "_insert")}; DROP TRIGGER {Quote(name + "_update")}";

    // SQLITE_CONSTRAINT_CHECK (275) and SQLITE_CONSTRAINT_TRIGGER (1811), which RAISE(ABORT) reports.
    public override bool IsCheckViolation(DbException exception) =>
        exception is SqliteException { SqliteExtendedErrorCode: 275 or 1811 };

    public override string WithWriterWait(string connection, int seconds) =>
        new SqliteConnectionStringBuilder(connection) { DefaultTimeout = seconds }.ConnectionString;

    // SQLITE_BUSY (5): the write lock stayed held for the whole busy timeout.
    public override bool IsWriterExcluded(DbException exception) =>
        exception is SqliteException { SqliteErrorCode: 5 };

    // SQLite isolates every transaction serializably; Microsoft.Data.Sqlite reports the level it
    // used.
    public override IsolationLevel ReportedIsolation(IsolationLevel requested) =>
        requested == IsolationLevel.ReadUncommitted
            ? IsolationLevel.ReadUncommitted
            : IsolationLevel.Serializable;
}

// SQLite needs no server: each proof gets its own database file in a directory the suite removes.
public sealed class SqliteFixture : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "gloaming-sqlite-" + Guid.NewGuid().ToString("N")
    );

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
        return ValueTask.CompletedTask;
    }

    public string CreateDatabase() =>
        new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".db"),
            Pooling = false,
            DefaultTimeout = 10,
        }.ConnectionString;
}
