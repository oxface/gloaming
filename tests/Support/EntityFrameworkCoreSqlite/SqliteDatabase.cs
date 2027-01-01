using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tests.Infrastructure;

public sealed class SqliteDatabase(SqliteFixture sqlite) : TestDatabase
{
    public override DatabaseProvider Provider => DatabaseProvider.Sqlite;

    public override Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) =>
        Task.FromResult(sqlite.CreateDatabase());

    public override DbContextOptionsBuilder Use(
        DbContextOptionsBuilder options,
        string connection
    ) => options.UseSqlite(connection);

    public override DbContextOptionsBuilder UseRetries(
        DbContextOptionsBuilder options,
        string connection,
        int maxRetryCount
    ) =>
        options.UseSqlite(connection, provider =>
            provider.ExecutionStrategy(dependencies => new BusyRetries(dependencies, maxRetryCount))
        );

    public override DbException TransientFailure() => new SqliteException("database is locked", 5);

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

    // A trigger, unlike an added check, ignores the rows that the table already holds.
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

    // Triggers check each new row, and unlike an added check, not the rows already there.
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

    // The driver's default is IMMEDIATE, which takes the write lock.
    public override Task<DbTransaction> BeginUnlockedAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) =>
        Task.FromResult<DbTransaction>(
            ((SqliteConnection)connection).BeginTransaction(deferred: true)
        );

    // SQLite locks the whole database.
    public override async Task<DbConnection> HoldTableAsync(
        DbConnection waiter,
        string connection,
        string schema,
        string table,
        CancellationToken cancellationToken
    ) => await SqliteLockWait.HoldDatabaseAsync((SqliteConnection)waiter, cancellationToken);

    public override Task CancelOnceItWaitsAsync(
        DbConnection waiter,
        string connection,
        Func<Task> operation,
        CancellationTokenSource caller,
        CancellationToken cancellationToken
    ) => SqliteLockWait.CancelOnceItWaitsAsync((SqliteConnection)waiter, operation, caller);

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

    // The provider has no retrying strategy, so this is one as a consumer writes it.
    private sealed class BusyRetries(ExecutionStrategyDependencies dependencies, int maxRetryCount)
        : ExecutionStrategy(dependencies, maxRetryCount, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) =>
            exception is SqliteException { SqliteErrorCode: 5 };
    }
}
