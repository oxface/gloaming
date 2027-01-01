using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Tests.Infrastructure;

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

    // The same with an execution strategy that has this many retries, by EnableRetryOnFailure where
    // the provider has it.
    public abstract DbContextOptionsBuilder UseRetries(
        DbContextOptionsBuilder options,
        string connection,
        int maxRetryCount
    );

    // A new failure of the driver that the strategy of UseRetries takes for transient, as of a lost
    // connection or a busy database.
    public abstract DbException TransientFailure();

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

    // Whether a native exception reports a unique or primary-key violation.
    public abstract bool IsUniqueViolation(DbException exception);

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

    // Waits until some session of the database waits on another session's lock. A single-writer
    // database shows none: its competitor cannot even begin.
    public virtual Task WaitForBlockedSessionAsync(
        string connection,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException($"{Provider} has no concurrent writer to block.");

    // Begins a caller's transaction that holds no lock yet.
    public virtual async Task<DbTransaction> BeginUnlockedAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

    // Another session that holds the table until it is disposed, so that every statement of the
    // waiter that needs the table waits.
    public virtual async Task<DbConnection> HoldTableAsync(
        DbConnection waiter,
        string connection,
        string schema,
        string table,
        CancellationToken cancellationToken
    )
    {
        var holder = Connect(connection);
        await holder.OpenAsync(cancellationToken);
        await using var hold = holder.CreateCommand();
        hold.Transaction = await holder.BeginTransactionAsync(cancellationToken);
        hold.CommandText = LockTableSql(schema, table);
        await hold.ExecuteNonQueryAsync(cancellationToken);
        return holder;
    }

    // Runs the operation on the waiter, which another session's lock keeps waiting, and cancels the
    // caller during that wait. Ends as the operation does.
    public virtual async Task CancelOnceItWaitsAsync(
        DbConnection waiter,
        string connection,
        Func<Task> operation,
        CancellationTokenSource caller,
        CancellationToken cancellationToken
    )
    {
        var waiting = operation();
        await WaitForBlockedSessionAsync(connection, cancellationToken);
        await CancelledWait.CancelAsync(waiting, caller);
    }

    // A connection string to the same database whose BEGIN waits at most the given seconds for
    // another writer. Only a single-writer database's BEGIN waits; elsewhere it is unchanged.
    public virtual string WithWriterWait(string connection, int seconds) => connection;

    // Whether a native exception reports that another writer's open transaction held the lock.
    public virtual bool IsWriterExcluded(DbException exception) => false;

    // The isolation level a transaction begun at the requested level reports.
    public virtual IsolationLevel ReportedIsolation(IsolationLevel requested) => requested;

    // A statement that bounds how long the session's later lock waits last, in milliseconds,
    // before they fail. A single-writer database has no lock wait to bound.
    public virtual string LockWaitSql(int milliseconds) =>
        throw new NotSupportedException($"{Provider} has no lock wait to bound.");

    // A statement that takes the whole table until its transaction ends, so that every other
    // session's statement on it waits.
    public virtual string LockTableSql(string schema, string table) =>
        throw new NotSupportedException($"{Provider} has no table lock.");

    // A query whose string column "Value" lists each character column of the tables as
    // "table.column=length", with an empty length when the column is unbounded.
    public virtual string TextColumnLengthsSql(string schema, IEnumerable<string> tables) =>
        throw new NotSupportedException($"{Provider} lists no column lengths.");
}
