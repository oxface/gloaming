using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Classifies a failed save of event-stream rows, so a caller can retry a lost race
/// without matching provider constraint names.</summary>
public static class EventStreamConflicts
{
    // SQLSTATE serialization_failure and deadlock_detected. Npgsql 11 reports both as
    // DbUpdateConcurrencyException; they are transient database failures, not a stream race.
    private const string SerializationFailure = "40001";
    private const string DeadlockDetected = "40P01";

    /// <summary>Returns whether a failed save lost to another writer of the same stream.</summary>
    /// <remarks>
    /// <para>True for a concurrency failure or a unique violation whose entries are all stream
    /// headers, event rows or inline state rows. After true, reload in a fresh context and decide
    /// again.</para>
    /// <para>A failure that also names any other row returns false. On PostgreSQL and SQLite that
    /// covers a unique violation in a table the save shares with the append; on SQL Server EF can
    /// name an event row instead, and with the database's rule the answer is then true. The package
    /// README states this limit and its remedy under "Classifying a lost race". Npgsql can report
    /// every row of a failed command batch, so a lost race in a save that writes other rows also
    /// returns false.</para>
    /// <para>This overload recognizes a unique violation by SQLSTATE 23505 in
    /// <see cref="DbException.SqlState"/>, which Npgsql reports. Microsoft.Data.SqlClient and
    /// Microsoft.Data.Sqlite leave it null, so on those databases a lost insert returns false: pass
    /// the database's rule to
    /// <see cref="IsStreamConflict(DbUpdateException, IUniqueViolationClassifier)"/>. A lost
    /// concurrency-token update (<see cref="DbUpdateConcurrencyException"/>) of those rows returns
    /// true whatever the provider.</para>
    /// <para>A failure caused by a database serialization failure (SQLSTATE 40001) or deadlock
    /// (40P01) returns false whatever exception type the provider reports it as. Npgsql 11 reports
    /// both as a <see cref="DbUpdateConcurrencyException"/> whose inner exception chain holds the
    /// <see cref="DbException"/>; any exception in that chain carrying either SQLSTATE decides,
    /// even beneath a wrapper that has none. Retrying those is the caller's policy, decided from
    /// the <see cref="DbException.SqlState"/> in its own handler.</para>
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
            && !CausedBySerializationFailureOrDeadlock(failure)
            && (
                failure is DbUpdateConcurrencyException
                || failure.InnerException is DbException inner
                    && uniqueViolations.IsUniqueViolation(inner)
            );
    }

    // The whole inner chain: a DbException wrapper without a SQLSTATE must not hide its cause's.
    private static bool CausedBySerializationFailureOrDeadlock(Exception failure)
    {
        for (
            Exception? inner = failure.InnerException;
            inner is not null;
            inner = inner.InnerException
        )
        {
            if (inner is DbException { SqlState: SerializationFailure or DeadlockDetected })
                return true;
        }

        return false;
    }

    // SQLSTATE unique_violation; of the drivers the suites run, only Npgsql reports it.
    private sealed class SqlStateUniqueViolations : IUniqueViolationClassifier
    {
        internal static readonly SqlStateUniqueViolations Instance = new();

        public bool IsUniqueViolation(DbException exception) => exception.SqlState == "23505";
    }
}
