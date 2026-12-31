using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Enqueues outgoing messages in one owning module's outbox.</summary>
/// <typeparam name="TStore">The key naming the module's outbox registration, such as its EF context
/// type. It is never resolved to a store.</typeparam>
public interface IOutbox<TStore>
{
    /// <summary>Inserts the message at once on the caller's open transaction.</summary>
    /// <remarks>
    /// Does not commit or publish. The message becomes dispatchable when the caller commits the
    /// transaction, together with the caller's other writes in it, and disappears with them on
    /// rollback. Commit only when every write in the transaction succeeded: a caller that commits
    /// after a failed business write commits the message too. An EF caller begins the transaction
    /// through its context and passes <c>GetDbTransaction()</c>. A duplicate message identity fails
    /// the insert. Each store bounds the payload's size with its own budget,
    /// <see cref="Gloaming.Json.JsonAdmission.DefaultMaxBytes"/> (1 MiB of UTF-8 JSON text) unless
    /// configured otherwise.
    /// </remarks>
    /// <param name="transaction">The caller's open transaction; its connection runs the insert.</param>
    /// <param name="message">The message to enqueue.</param>
    /// <param name="cancellationToken">Cancels the insert.</param>
    /// <returns>A task that completes when the row is inserted in the transaction.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="System.Text.Json.JsonException">The payload's JSON text is longer than the
    /// store's budget; nothing is written.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current or the
    /// transaction has ended.</exception>
    Task EnqueueAsync(
        DbTransaction transaction,
        OutgoingMessage message,
        CancellationToken cancellationToken = default
    );

    /// <summary>Checks that the outbox accepts the message, without storing it.</summary>
    /// <remarks>
    /// <para>
    /// A caller that writes other rows before it enqueues calls this first, so that a refused
    /// message leaves nothing behind. A workflow does so before it writes its row. Gloaming's
    /// outboxes check the payload's size here, with the same budget as
    /// <see cref="EnqueueAsync"/>, which checks it again.
    /// </para>
    /// <para>
    /// The check is not a promise: the enqueue can still fail for what only the database knows,
    /// such as a duplicate message identity.
    /// </para>
    /// <para>
    /// The default body accepts every message, so an outbox that doesn't implement this member
    /// refuses a message only when it is enqueued. An outbox that passes its messages to another
    /// one passes this call on too. An implementation uses no database and changes nothing.
    /// </para>
    /// </remarks>
    /// <param name="message">The message to check.</param>
    /// <exception cref="System.Text.Json.JsonException">The payload's JSON text is longer than the
    /// store's budget.</exception>
    void Admit(OutgoingMessage message) { }
}
