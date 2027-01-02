using System.Data.Common;
using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Classifies a failed save of event-stream rows, so a caller can retry a lost race
/// without matching provider constraint names.</summary>
public static class EventStreamConflicts
{
    /// <summary>Returns whether a failed save lost to another writer of the same stream.</summary>
    /// <remarks>
    /// <para>True for a concurrency failure or a unique violation whose entries are all stream
    /// headers, event rows or inline state rows. After true, reload in a fresh context and decide
    /// again, a limited number of times.</para>
    /// <para>A violated unique index or alternate key of the application's own on those tables
    /// returns false when it can be told apart. Npgsql reports the constraint's name: the answer is
    /// false when EF's model has that name on a table of the named rows, unless the constraint's
    /// columns include the primary key or the event position. Any other name returns true. Without a
    /// name, as from Microsoft.Data.SqlClient, the answer is false only when every named row is an
    /// update or a deletion, because each lost race that ends in a unique violation inserts a row; a
    /// new stream that violates the application's index then returns true. When one insert violates
    /// both the stream's key and the application's index, PostgreSQL reports only one of them, and the
    /// answer follows that one.</para>
    /// <para>A failure that also names any other row returns false. On PostgreSQL and SQLite that
    /// covers a unique violation in a table the save shares with the append; on SQL Server EF can
    /// name an event row instead, and with the database's rule the answer is then true. The package
    /// README states this limit and its remedy under "Classifying a lost race". Npgsql can report
    /// every row of a failed command batch, so a lost race in a save that writes other rows also
    /// returns false.</para>
    /// <para>This overload recognizes a unique violation by SQLSTATE 23505 in
    /// <see cref="DbException.SqlState"/>, which Npgsql reports. Microsoft.Data.SqlClient and
    /// Microsoft.Data.Sqlite leave it null, so on those databases a lost insert returns false. On
    /// SQL Server, pass the classifier of the package
    /// <c>Gloaming.EventSourcing.EntityFrameworkCore.SqlServer</c> to
    /// <see cref="IsStreamConflict(DbUpdateException, IUniqueViolationClassifier)"/>; on SQLite the
    /// single writer prevents that race. A lost concurrency-token update
    /// (<see cref="DbUpdateConcurrencyException"/>) of those rows returns true whatever the
    /// provider.</para>
    /// <para>A failure caused by a database serialization failure (SQLSTATE 40001) or deadlock
    /// (40P01) returns false whatever exception type the provider reports it as. Npgsql 11 reports
    /// both as a <see cref="DbUpdateConcurrencyException"/> whose inner exception chain holds the
    /// <see cref="DbException"/>; any exception in that chain carrying either SQLSTATE decides,
    /// even beneath a wrapper that has none. Retrying those is the caller's policy:
    /// <see cref="DatabaseFailures.IsSerializationFailureOrDeadlock"/> recognizes them in its own
    /// handler.</para>
    /// </remarks>
    /// <param name="failure">The failure of the save.</param>
    /// <returns>True when the save lost a race for the stream.</returns>
    public static bool IsStreamConflict(DbUpdateException failure) =>
        IsStreamConflict(failure, SqlStateUniqueViolations.Instance);

    /// <summary>Returns whether a failed save lost to another writer of the same stream,
    /// recognizing a unique violation with the database's own rule.</summary>
    /// <remarks>The rule is asked about the failure's inner <see cref="DbException"/>. Everything
    /// else is as for <see cref="IsStreamConflict(DbUpdateException)"/>.</remarks>
    /// <param name="failure">The failure of the save.</param>
    /// <param name="uniqueViolations">The database's rule for a unique violation.</param>
    /// <returns>True when the save lost a race for the stream.</returns>
    public static bool IsStreamConflict(
        DbUpdateException failure,
        IUniqueViolationClassifier uniqueViolations
    )
    {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentNullException.ThrowIfNull(uniqueViolations);

        return failure.Entries.Count > 0
            && failure.Entries.All(entry =>
                entry.Entity is IEventStreamRecord or IStoredEventRecord or IInlineStateRecord
            )
            && !DatabaseFailures.IsSerializationFailureOrDeadlock(failure)
            && (
                failure is DbUpdateConcurrencyException
                || failure.InnerException is DbException inner
                    && uniqueViolations.IsUniqueViolation(inner)
                    && !ViolatesOwnConstraint(failure, inner)
            );
    }

    // Whether the unique violation is certainly of the application's own index or alternate key.
    // Whatever can't be told apart is not: a wrong answer here would turn a lost race into an error.
    private static bool ViolatesOwnConstraint(DbUpdateException failure, DbException violation)
    {
        // Npgsql's entry, read without a reference to Npgsql. Only without a name do the rows decide:
        // when a statement of the batch returns values, Npgsql's EF provider can name an updated row
        // for a later insert that failed. A detached row tells nothing about what was saved.
        if (violation.Data["ConstraintName"] is not string name)
            return failure.Entries.All(entry =>
                entry.State is EntityState.Modified or EntityState.Deleted
            );

        bool[] lostRaces = failure
            .Entries.SelectMany(entry => entry.Metadata.GetTableMappings())
            .SelectMany(mapping =>
                UniqueColumns(mapping.Table, name)
                    .Select(columns => IdentifiesAStreamRow(mapping, columns))
            )
            .ToArray();
        return lostRaces.Length > 0 && !lostRaces.Contains(true);
    }

    // The columns of each unique constraint and index that the table has under the name.
    private static IEnumerable<IReadOnlyList<IColumn>> UniqueColumns(ITable table, string name) =>
        table
            .UniqueConstraints.Where(constraint => constraint.Name == name)
            .Select(constraint => constraint.Columns)
            .Concat(
                table
                    .Indexes.Where(index => index.IsUnique && index.Name == name)
                    .Select(index => index.Columns)
            );

    // Equal values in these columns are equal primary keys or equal event positions. That holds for
    // the stream's own constraints, and for one of the application's that adds columns to them.
    private static bool IdentifiesAStreamRow(ITableMapping mapping, IReadOnlyList<IColumn> columns)
    {
        if (mapping.Table.PrimaryKey is { } key && key.Columns.All(columns.Contains))
            return true;

        return typeof(IStoredEventRecord).IsAssignableFrom(mapping.TypeBase.ClrType)
            && IsIncluded(nameof(IStoredEventRecord.StreamId))
            && IsIncluded(nameof(IStoredEventRecord.StreamVersion));

        bool IsIncluded(string property) =>
            mapping.TypeBase.FindProperty(property) is { } mapped
            && mapping.Table.FindColumn(mapped) is { } column
            && columns.Contains(column);
    }

    // SQLSTATE unique_violation; of the drivers the suites run, only Npgsql reports it.
    private sealed class SqlStateUniqueViolations : IUniqueViolationClassifier
    {
        internal static readonly SqlStateUniqueViolations Instance = new();

        public bool IsUniqueViolation(DbException exception) => exception.SqlState == "23505";
    }
}
