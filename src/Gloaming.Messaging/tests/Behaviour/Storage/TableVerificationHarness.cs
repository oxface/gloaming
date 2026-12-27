using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// One database's part of the table verification suite: a fresh database, the package's DDL texts,
// and how that database writes what the scenarios change.
public abstract class TableVerificationHarness : IAsyncDisposable
{
    private int _tables;

    // An open connection that may create tables.
    public abstract DbConnection Connection { get; }

    // Another open connection to the same database, which the caller disposes.
    public abstract Task<DbConnection> OpenAsync();

    public abstract IReadOnlyList<VerifiedDdl> Texts { get; }

    // A name with a quote character that the package must double.
    protected abstract StorageTable Table(int number);

    // The definitions that differ from the given one only in type or length; empty where the
    // column's own check allows no other.
    public abstract IEnumerable<string> OtherTypes(string definition);

    // The definition with another collation, or null for a column without one.
    public abstract string? OtherCollation(string definition);

    // Columns that an application may add: they refuse no insert.
    public abstract IReadOnlyList<string> AcceptedColumns { get; }

    // What an application may add to a table beside columns.
    public abstract IReadOnlyList<string> AcceptedStatements(string quotedTable);

    // Counts the session's temporary tables.
    public abstract string TemporaryTablesSql { get; }

    // Begins a transaction with SQL text, as a migration script does.
    public virtual string BeginSql => "BEGIN";

    // The role of a text with a unique key beside the primary key, and that text with the key in
    // the database's other form: a unique constraint as a unique index, or the reverse.
    public abstract string UniqueRole { get; }

    public abstract string WithOtherUniqueForm(string sql);

    // Makes a statement on the connection fail soon if it waits for another connection.
    public abstract Task BoundWaitsAsync();

    // Another session that keeps a verification of the table on Connection waiting until it is
    // disposed.
    public abstract Task<DbConnection> HoldVerificationAsync(string quotedTable);

    // Runs the verification on Connection, which that session keeps waiting, and cancels the caller
    // during the wait. Ends as the verification does.
    public abstract Task CancelOnceItWaitsAsync(
        Func<Task> verification,
        CancellationTokenSource caller
    );

    // Whether the exception is what the driver throws for the statement that waited, once its
    // caller has cancelled.
    public abstract bool IsWaitFailure(Exception? failure);

    public abstract ValueTask DisposeAsync();

    public IReadOnlyList<StorageTable> NewTables(VerifiedDdl ddl) =>
        [.. Enumerable.Range(0, ddl.Tables).Select(_ => Table(++_tables))];

    public async Task ExecuteAsync(string sql)
    {
        await using var command = Connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    public async Task<long> CountAsync(string sql)
    {
        await using var command = Connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(TestContext.Current.CancellationToken),
            System.Globalization.CultureInfo.InvariantCulture
        );
    }

    // The differences that the verification reports of tables created from the given text, without
    // the message's first line; none when it passes.
    public async Task<string[]> DifferencesAsync(
        VerifiedDdl ddl,
        IReadOnlyList<StorageTable> tables,
        string sql
    )
    {
        await ExecuteAsync(sql);
        string[] differences;
        try
        {
            await ddl.Verify(Connection, tables, TestContext.Current.CancellationToken);
            return [];
        }
        catch (InvalidOperationException failure)
        {
            differences = failure.Message.Split('\n')[1..];
        }

        Assert.NotEmpty(differences);
        Assert.All(differences, difference =>
            Assert.Contains(tables, table =>
                difference.Contains(table.ToString(), StringComparison.Ordinal)
            )
        );
        return differences;
    }
}
