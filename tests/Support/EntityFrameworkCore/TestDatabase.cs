using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tests.Infrastructure;

/// <summary>The databases a provider-neutral behaviour suite runs on.</summary>
public enum DatabaseProvider
{
    PostgreSql = 1,
    SqlServer = 2,
    Sqlite = 3,
}

// A provider harness for a provider-neutral EF behaviour suite: it creates a fresh database per
// call, selects the EF provider, maps what the consumer maps per provider, and supplies the few
// SQL fragments a proof writes by hand. Each database suite derives every behaviour class once
// and passes its harness.
public abstract class TestDatabase
{
    // The consumer's JSON text mapping on a provider without a native JsonElement mapping, as
    // docs/compatibility.md shows it. The comparer keeps the exact text, as a tracked value would.
    private static readonly ValueConverter<JsonElement, string> JsonText = new(
        value => value.GetRawText(),
        text => JsonElement.Parse(text, default)
    );

    private static readonly ValueComparer<JsonElement> JsonTextComparer = new(
        (left, right) => left.GetRawText() == right.GetRawText(),
        value => value.GetRawText().GetHashCode(StringComparison.Ordinal),
        value => value.Clone()
    );

    public abstract DatabaseProvider Provider { get; }

    // Creates an empty database and returns its connection string.
    public abstract Task<string> CreateDatabaseAsync(CancellationToken cancellationToken);

    // Selects this database's EF provider on the options.
    public abstract DbContextOptionsBuilder Use(DbContextOptionsBuilder options, string connection);

    public DbContextOptionsBuilder<TContext> Use<TContext>(
        DbContextOptionsBuilder<TContext> options,
        string connection
    )
        where TContext : DbContext
    {
        Use((DbContextOptionsBuilder)options, connection);
        return options;
    }

    // A connection string that names no reachable database, for proofs that must not open one.
    public abstract string UnreachableConnection { get; }

    // An EF-free connection to the same database, not yet open.
    public abstract DbConnection Connect(string connection);

    // The column type a consumer maps JSON text or JsonElement values to.
    public abstract string JsonColumnType { get; }

    // Maps a JsonElement property as this database stores JSON: natively on PostgreSQL, as text
    // through a value converter elsewhere.
    public virtual PropertyBuilder<JsonElement> MapJson(PropertyBuilder<JsonElement> json) =>
        json.HasColumnType(JsonColumnType).HasConversion(JsonText, JsonTextComparer);

    // A quoted identifier in this database's syntax.
    public abstract string Quote(string identifier);

    // A quoted table name. SQLite has no schemas, and its EF provider ignores the configured one.
    public virtual string Table(string schema, string table) => Quote(schema) + "." + Quote(table);

    // A SQL expression for the database's current time, as a column default.
    public abstract string CurrentTimeSql { get; }

    // A SQL expression for a JSON object with one integer member, in this database's JSON column
    // representation. It contains no braces, so it fits a raw SQL format string.
    public abstract string JsonObjectSql(string name, int value);

    // Statements that make every later insert into the table fail, and that undo it.
    public virtual string RejectInsertsSql(string schema, string table, string name) =>
        $"ALTER TABLE {Table(schema, table)} ADD CONSTRAINT {Quote(name)} CHECK (1 = 0)";

    public virtual string AllowInsertsSql(string schema, string table, string name) =>
        $"ALTER TABLE {Table(schema, table)} DROP CONSTRAINT {Quote(name)}";

    // Whether EF's provider translates ORDER BY and range comparisons on DateTimeOffset; every
    // provider translates equality.
    public virtual bool TranslatesDateTimeOffsetOrdering => true;

    // Whether one open transaction excludes every other writer from beginning one. EF's SQLite
    // provider begins IMMEDIATE transactions, which take the database write lock at BEGIN.
    public virtual bool SingleWriter => false;

    // Whether a read waits for another transaction's uncommitted write to the rows it reads
    // instead of reading their last committed version: SQL Server with READ_COMMITTED_SNAPSHOT
    // off, its default for a new database.
    public virtual bool ReadsWaitForWriters => false;

    // The value the database returns for a stored DateTimeOffset.
    public virtual DateTimeOffset Stored(DateTimeOffset value) => value;

    // Whether a native exception reports a unique or primary-key violation.
    public abstract bool IsUniqueViolation(DbException exception);

    // Whether keys that differ only in case or trailing spaces compare equal under the database's
    // default collation, as on SQL Server (case-insensitive SQL_Latin1_General_CP1_CI_AS, and =
    // pads trailing spaces under every collation); PostgreSQL and SQLite compare text exactly.
    public virtual bool DefaultCollationIgnoresCase => false;

    // Whether the driver reports SQLSTATE codes through DbException.SqlState. Only Npgsql does;
    // SqlClient and Microsoft.Data.Sqlite leave it null and report their own error numbers.
    public virtual bool ReportsSqlState => false;

    public override string ToString() => Provider.ToString();

    // Registers this database's EF provider services, for a proof that gives EF its own internal
    // service provider and so its own query cache.
    public abstract IServiceCollection AddEntityFramework(IServiceCollection services);

    // A SQL expression for a DateTimeOffset column moved by whole seconds, in its stored form.
    public abstract string AddSecondsSql(string column, int seconds);

    // A SQL expression reading an integer member of a JSON column.
    public abstract string JsonIntegerSql(string column, string member);

    // Statements that make every later insert or update of a table row fail unless the condition
    // holds, and that undo it. The condition receives the qualifier of the new row's columns.
    public virtual string AddCheckSql(
        string schema,
        string table,
        string name,
        Func<string, string> condition
    ) =>
        $"ALTER TABLE {Table(schema, table)} ADD CONSTRAINT {Quote(name)} CHECK ({condition(string.Empty)})";

    public virtual string DropCheckSql(string schema, string table, string name) =>
        $"ALTER TABLE {Table(schema, table)} DROP CONSTRAINT {Quote(name)}";

    // Whether a native exception reports a failed check from AddCheckSql.
    public abstract bool IsCheckViolation(DbException exception);

    // A scalar query counting the sessions of the current database that wait on another
    // session's lock. A single-writer database has none: its competitor cannot even begin.
    public virtual string BlockedSessionsSql =>
        throw new NotSupportedException($"{Provider} has no concurrent writer to block.");

    // Waits until some session of the database waits on another session's lock.
    public async Task WaitForBlockedSessionAsync(
        string connection,
        CancellationToken cancellationToken
    )
    {
        await using var observer = Connect(connection);
        await observer.OpenAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            await using var command = observer.CreateCommand();
            command.CommandText = BlockedSessionsSql;
            if (
                Convert.ToInt64(
                    await command.ExecuteScalarAsync(timeout.Token),
                    CultureInfo.InvariantCulture
                ) > 0
            )
                return;

            await Task.Delay(20, timeout.Token);
        }
    }

    // A connection string to the same database whose BEGIN waits at most the given seconds for
    // another writer. Only a single-writer database's BEGIN waits; elsewhere it is unchanged.
    public virtual string WithWriterWait(string connection, int seconds) => connection;

    // Whether a native exception reports that another writer's open transaction held the lock.
    public virtual bool IsWriterExcluded(DbException exception) => false;

    // The isolation level a transaction begun at the requested level reports.
    public virtual IsolationLevel ReportedIsolation(IsolationLevel requested) => requested;

    // A query whose single bool column "Value" reports whether the caller's transaction took the
    // exclusive transaction-scoped application lock on key without waiting. A single-writer
    // database has no application locks: its transaction already holds the write lock.
    public virtual string TryTransactionLockSql(long key) =>
        throw new NotSupportedException($"{Provider} has no transaction-scoped application lock.");

    // A statement that bounds how long the session's later lock waits last, in milliseconds,
    // before they fail. A single-writer database has no lock wait to bound.
    public virtual string LockWaitSql(int milliseconds) =>
        throw new NotSupportedException($"{Provider} has no lock wait to bound.");

    // A query whose string column "Value" lists each character column of the tables as
    // "table.column=length", with an empty length when the column is unbounded.
    public virtual string TextColumnLengthsSql(string schema, IEnumerable<string> tables) =>
        throw new NotSupportedException($"{Provider} lists no column lengths.");

    // Whether the schema records a declared maximum length for a bounded string column.
    public virtual bool DeclaresTextLength => true;
}
