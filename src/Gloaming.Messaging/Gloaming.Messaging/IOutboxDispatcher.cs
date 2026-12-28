using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Dispatches the outgoing messages stored in one owning module's outbox.</summary>
/// <typeparam name="TStore">The key naming the module's outbox registration, such as its EF context
/// type. It is never resolved to a store.</typeparam>
public interface IOutboxDispatcher<TStore>
{
    /// <summary>Claims at most one committed message, publishes it outside any transaction and
    /// records the outcome.</summary>
    /// <remarks>
    /// The dispatcher begins its own short transactions on <paramref name="connection"/>: the
    /// claim, then completion or failure accounting. Pass an open connection with no transaction on
    /// it; the dispatcher never opens, closes or disposes it. A result is a durable outcome; an
    /// exception reports none. A publisher exception, or a publication past
    /// three quarters of the lease, is recorded under the claim's fence and returns
    /// FailureRecorded, or ClaimLost when a successor had claimed the row. The fence is the claim's
    /// lease token: an expired lease that no successor claimed still records the outcome. A row
    /// whose stored values no longer form an envelope is dead-lettered under the same fence,
    /// without calling the publisher or its failure policy, and returns the same two results. The
    /// token governs the claim and the publisher. No commit takes it, and completion and failure
    /// accounting ignore it once the publisher has returned or thrown. A storage failure before the
    /// claim's commit propagates as the driver threw it, and nothing is claimed. An exception is not
    /// logged; the caller logs it.
    /// <para>
    /// The call throws an exception of the host's logger or of a telemetry listener once the
    /// outcome is recorded, the first one of several. It then takes precedence over cancellation. A
    /// listener that throws before the message's publication starts prevents that publication, and
    /// the claim expires with its lease.
    /// </para>
    /// </remarks>
    /// <param name="connection">An open connection to the outbox's database with no transaction on it.</param>
    /// <param name="cancellationToken">Governs the claim and the publisher.</param>
    /// <returns>The durable outcome of this attempt.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled during the claim, and the
    /// publisher is not called: before the claim's commit nothing is claimed, and during it the claim
    /// is committed. Or the token was cancelled during the publication, and the publisher threw a
    /// cancellation or an exception that has a <see cref="DbException"/> in it, which is the inner
    /// exception. No failure is recorded; a committed claim expires with its lease.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, or the connection
    /// is not open or already has a transaction; nothing is claimed. For a transaction begun as SQL text,
    /// SQLite throws the driver's own exception instead.</exception>
    /// <exception cref="OutboxClaimNotConfirmedException">The claim's commit was not confirmed, also
    /// when the token was cancelled meanwhile; the inner exception is the storage failure. Nothing was
    /// published, and a claim that was written expires with its lease. The exception's
    /// <see cref="OutboxClaimNotConfirmedException.MessageIds"/> holds the message that the claim
    /// selected, or is empty when it found none.</exception>
    /// <exception cref="OutboxCompletionException">The publisher returned, but marking the message
    /// dispatched was not confirmed; the inner exception is the storage failure. This takes
    /// precedence over an exception of the host's logger or of a telemetry listener.</exception>
    /// <exception cref="OutboxFailureAccountingException">The publisher or the envelope rebuild
    /// failed, and recording that failure was not confirmed. This takes precedence over an
    /// exception of the host's logger or of a telemetry listener.</exception>
    /// <exception cref="InvalidDataException">The stored ID of the next message can't be read,
    /// which can happen only where the database stores it as text. Nothing is recorded, so every
    /// call throws until that row is corrected or removed.</exception>
    Task<OutboxDispatchResult> DispatchNextAsync(
        DbConnection connection,
        CancellationToken cancellationToken = default
    );

    /// <summary>Claims up to <paramref name="batchSize"/> messages, publishes them outside
    /// the claim transaction and commits their outcomes in groups.</summary>
    /// <remarks>
    /// The batch takes eligible messages without waiting to fill. They share one lease token
    /// and publication deadline. The dispatcher starts calls in claim order. The publisher
    /// must allow overlapping calls (<see cref="IMessagePublisher.PublishAsync"/>).
    /// <para>
    /// Each recording step commits accepted messages together, then records failures in
    /// another transaction, skipping empty groups. The policy decides each publication
    /// failure. An unreadable envelope goes straight to a dead letter. Each write checks
    /// the lease token. A replaced token counts as a lost claim. After cancellation or
    /// the deadline the dispatcher records known outcomes first. It waits for all remaining
    /// calls to end before it records their outcomes.
    /// </para>
    /// <para>
    /// A result accounts for every claimed message. Cancellation can prevent or interrupt
    /// publication. Completion and failure accounting ignore the caller's token.
    /// </para>
    /// <para>
    /// The call throws an exception of the host's logger or of a telemetry listener once every
    /// outcome is recorded, the first one of several. It then takes precedence over cancellation. A
    /// listener that throws before a message's publication starts prevents that publication, and one
    /// that throws when the batch's span starts or its size is measured prevents all of them. Those
    /// claims expire with their lease.
    /// </para>
    /// </remarks>
    /// <param name="connection">An open connection to the outbox's database with no transaction on it.
    /// The publisher must not use it.</param>
    /// <param name="batchSize">The most messages to claim, from 1 through
    /// <see cref="MessagingStorageRules.MaxDispatchBatchSize"/>.</param>
    /// <param name="cancellationToken">Governs the claim and the publisher.</param>
    /// <returns>How many messages have each durable outcome; none when no message could be
    /// claimed.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is outside its
    /// limits; nothing is claimed.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels during the claim
    /// or prevents or interrupts at least one publication. Those messages stay uncharged.
    /// A committed claim expires with its lease.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, or the connection
    /// is not open or already has a transaction; nothing is claimed. For a transaction begun as SQL text,
    /// SQLite throws the driver's own exception instead.</exception>
    /// <exception cref="OutboxClaimNotConfirmedException">The claim's commit was not confirmed. Nothing
    /// was published, and a claim that was written expires with its lease. The exception's
    /// <see cref="OutboxClaimNotConfirmedException.MessageIds"/> holds every message that the claim
    /// selected, in claim order.</exception>
    /// <exception cref="OutboxBatchNotConfirmedException">At least one completion or failure record was
    /// not confirmed. This takes precedence over cancellation and over an exception of the host's
    /// logger or of a telemetry listener. It names the unconfirmed writes and counts known outcomes.
    /// A publication that was prevented or interrupted appears in neither.</exception>
    /// <exception cref="InvalidDataException">The stored ID of a message that the batch would claim
    /// can't be read, which can happen only where the database stores it as text. Nothing is
    /// claimed.</exception>
    Task<OutboxBatchResult> DispatchBatchAsync(
        DbConnection connection,
        int batchSize,
        CancellationToken cancellationToken = default
    );
}
