using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Classifies a failed save of event-stream rows, so a caller can retry a lost race without matching provider constraint names.</summary>
public static class EventStreamConflicts
{
    // SQLSTATE unique_violation. DbException.SqlState keeps this provider-free; providers that
    // leave SqlState empty report a lost creation race as not a stream conflict.
    private const string UniqueViolation = "23505";

    /// <summary>
    /// Returns whether a failed save lost to another writer of the same stream: a concurrency
    /// failure or a unique violation whose entries are all stream headers, event envelopes or
    /// inline-state rows. Reload in a fresh context and decide again after a true result.
    /// </summary>
    /// <remarks>
    /// A failure that also names any other row, such as a unique violation in a table the save
    /// shares with the append, returns false. Npgsql can report every row of a failed command
    /// batch, so a lost race in a save that writes other rows also returns false.
    /// </remarks>
    public static bool IsStreamConflict(DbUpdateException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);

        return failure.Entries.Count > 0
            && failure.Entries.All(entry =>
                entry.Entity is IEventStreamRecord or IStoredEventRecord or IInlineStateRecord
            )
            && (
                failure is DbUpdateConcurrencyException
                || failure.InnerException is DbException { SqlState: UniqueViolation }
            );
    }
}
