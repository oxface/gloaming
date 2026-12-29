using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Stores incoming messages in one owning module's inbox, on the receiver's open
/// transaction.</summary>
/// <typeparam name="TStore">The key naming the module's inbox registration, such as its EF context
/// type. It is never resolved to a store.</typeparam>
public interface IInbox<TStore>
{
    /// <summary>Inserts the delivery, or compares it with the one already stored under the same
    /// identity.</summary>
    /// <remarks>
    /// Never commits; commit before acknowledging the transport. Several calls can share one
    /// transaction:
    /// <see href="https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/inbox.md#store-several-deliveries-in-one-transaction">the
    /// inbox guide</see> says in which order to make them and what a refusal leaves. Requires no
    /// ambient transaction; the storage package states the isolation it requires (ReadCommitted on
    /// PostgreSQL and SQL Server). A redelivery of a stored identity is AlreadyReceived, on every
    /// database, when the message name, schema version, tenant, correlation and causation are equal
    /// ordinally and the payloads are equal JSON values, as
    /// <see cref="System.Text.Json.JsonElement.DeepEquals"/> compares them; the trace context is
    /// not compared, and a stored payload that no longer parses differs. A receipt removed by
    /// retention can queue again. The login must be allowed to select the row it conflicts with,
    /// which is the consumer's to grant. Each store bounds the payload's size with its own budget,
    /// <see cref="Gloaming.Json.JsonAdmission.DefaultMaxBytes"/> (1 MiB of UTF-8 JSON text) unless
    /// configured otherwise; classify a refusal as an invalid envelope, as for a failed
    /// construction.
    /// </remarks>
    /// <param name="transaction">The receiver's open transaction; the receiver commits it.</param>
    /// <param name="subscriptionKey">The receiver's stable processing registration.</param>
    /// <param name="message">The admitted incoming envelope.</param>
    /// <param name="cancellationToken">Cancels intake.</param>
    /// <returns>The provisional intake outcome.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the operation
    /// completed; the driver's exception, if it threw one, is the inner exception. SQLite doesn't
    /// interrupt a wait for a lock: there this exception comes only when the lock is released or
    /// the command timeout passes, and the call has then written nothing. A call that gets the lock
    /// can also complete normally.</exception>
    /// <exception cref="ArgumentException">The subscription key is one that
    /// <see cref="MessagingStorageRules.AdmitKey"/> refuses; nothing is read or written.</exception>
    /// <exception cref="System.Text.Json.JsonException">The payload's JSON text is longer than the
    /// store's budget; nothing is read or written.</exception>
    /// <exception cref="InboxMessageConflictException">The stored delivery under this identity has
    /// other content; it is left unchanged.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, the
    /// transaction has ended, or its isolation is not the one the storage package
    /// requires.</exception>
    /// <exception cref="System.Data.DBConcurrencyException">The delivery was not inserted because
    /// of a stored row that could then not be read, for example one the role may not
    /// select.</exception>
    Task<InboxReceiveResult> ReceiveAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken = default
    );
}
