using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Enqueues outgoing messages in one owning module's outbox.</summary>
/// <typeparam name="TStore">The key naming the module's outbox registration, such as its EF context
/// type. It is never resolved to a store.</typeparam>
public interface IOutbox<TStore>
{
    /// <summary>Inserts the message at once on the caller's open transaction. Does not commit or publish.</summary>
    /// <remarks>
    /// The message becomes dispatchable when the caller commits the transaction, together with the
    /// caller's other writes in it, and disappears with them on rollback. Commit only when every write
    /// in the transaction succeeded: a caller that commits after a failed business write commits the
    /// message too. An EF caller begins the transaction through its context and passes
    /// <c>GetDbTransaction()</c>. A duplicate message identity fails the insert.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction; its connection runs the insert.</param>
    /// <param name="message">The admitted outgoing envelope.</param>
    /// <param name="cancellationToken">Cancels the insert.</param>
    /// <returns>A task that completes when the row is inserted in the transaction.</returns>
    Task EnqueueAsync(
        DbTransaction transaction,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    );
}
