using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Gloaming.Tests.Infrastructure;

/// <summary>The databases a provider-neutral behaviour suite runs on.</summary>
public enum DatabaseProvider
{
    PostgreSql,
    SqlServer,
    Sqlite,
}

// A provider harness for a provider-neutral EF behaviour suite: it creates a fresh database per
// call, selects the EF provider, maps what the consumer maps per provider, and supplies the few
// SQL fragments a proof writes by hand. Each database suite derives every behaviour class once
// and passes its harness.
public abstract class TestDatabase
{
    // The consumer's JSON text mapping on a provider without a native JsonElement mapping, as
    // the package READMEs show it. The comparer keeps the exact text, as a tracked value would.
    private static readonly ValueConverter<JsonElement, string> JsonText = new(
        value => value.GetRawText(),
        text => ParseJson(text)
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

    // Whether EF's provider translates ORDER BY and comparisons on DateTimeOffset.
    public virtual bool TranslatesDateTimeOffsetOrdering => true;

    // Whether one open transaction excludes every other writer from beginning one. EF's SQLite
    // provider begins IMMEDIATE transactions, which take the database write lock at BEGIN.
    public virtual bool SingleWriter => false;

    // The value the database returns for a stored DateTimeOffset.
    public virtual DateTimeOffset Stored(DateTimeOffset value) => value;

    // Whether a native exception reports a unique or primary-key violation.
    public abstract bool IsUniqueViolation(DbException exception);

    public override string ToString() => Provider.ToString();

    private static JsonElement ParseJson(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
