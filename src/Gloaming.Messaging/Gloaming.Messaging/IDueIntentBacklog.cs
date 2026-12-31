using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Counts the pending due intents of one owning module.</summary>
/// <remarks>A health check or a gauge calls it; nothing else does. Each call runs on the
/// caller's open transaction and changes nothing. Authorize every invocation in consumer code.</remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public interface IDueIntentBacklog<TStore>
{
    /// <summary>Reads the counts and the earliest due instant of every scope at a single database
    /// time.</summary>
    /// <remarks>Sees the rows visible to the statement, the caller's own uncommitted changes included.
    /// To count committed work only, use a separate transaction with no pending writes. The database's
    /// permissions apply; EF query filters do not.</remarks>
    /// <param name="transaction">The caller's open transaction, at the isolation the storage package
    /// requires.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The backlog of each scope that has pending occurrences, at the statement's database
    /// time.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the
    /// transaction has ended, or its isolation is not the one the storage package
    /// requires.</exception>
    Task<DueIntentBacklogSnapshot> ReadBacklogAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken = default
    );
}
