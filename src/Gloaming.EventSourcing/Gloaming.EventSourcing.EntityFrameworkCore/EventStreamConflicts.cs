using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Classifies a failed save of event-stream rows, so a caller can retry a lost race without matching provider constraint names.</summary>
public static class EventStreamConflicts
{
    // SQLSTATE unique_violation. DbException.SqlState keeps this provider-free; providers that
    // leave SqlState empty report a lost creation race as not a stream conflict.
    private const string UniqueViolation = "23505";

    // SQLSTATE serialization_failure and deadlock_detected. Npgsql 11 reports both as
    // DbUpdateConcurrencyException; they are transient database failures, not a stream race.
    private const string SerializationFailure = "40001";
    private const string DeadlockDetected = "40P01";

    /// <summary>
    /// Returns whether a failed save lost to another writer of the same stream: a concurrency
    /// failure or a unique violation whose entries are all stream headers, event envelopes or
    /// inline-state rows. Reload in a fresh context and decide again after a true result.
    /// </summary>
    /// <remarks>
    /// A failure that also names any other row, such as a unique violation in a table the save
    /// shares with the append, returns false. Npgsql can report every row of a failed command
    /// batch, so a lost race in a save that writes other rows also returns false. A failure
    /// caused by a database serialization failure (SQLSTATE 40001) or deadlock (40P01) returns
    /// false whatever exception type the provider reports it as; retrying those is the caller's
    /// policy, decided from the <see cref="DbException.SqlState"/> in its own handler.
    /// </remarks>
    public static bool IsStreamConflict(DbUpdateException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        return failure.Entries.Count > 0
            && failure.Entries.All(entry =>
                entry.Entity is IEventStreamRecord or IStoredEventRecord or IInlineStateRecord
            )
            && ProviderState(failure) is not (SerializationFailure or DeadlockDetected)
            && (
                failure is DbUpdateConcurrencyException
                || failure.InnerException is DbException { SqlState: UniqueViolation }
            );
    }

    private static string? ProviderState(Exception failure)
    {
        for (
            Exception? inner = failure.InnerException;
            inner is not null;
            inner = inner.InnerException
        )
        {
            if (inner is DbException database)
                return database.SqlState;
        }

        return null;
    }
}
