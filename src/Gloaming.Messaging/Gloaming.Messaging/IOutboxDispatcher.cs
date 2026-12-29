using System.Data.Common;

namespace Gloaming.Messaging;

/// <summary>Dispatches the outgoing messages stored in one owning module's outbox.</summary>
/// <typeparam name="TStore">The key naming the module's outbox registration, such as its EF context
/// type. It is never resolved to a store.</typeparam>
public interface IOutboxDispatcher<TStore>
{
    /// <summary>Claims up to <paramref name="batchSize"/> messages, publishes them outside any
    /// transaction and records their outcomes.</summary>
    /// <remarks>
    /// The dispatcher begins its own short transactions on <paramref name="connection"/>: the claim,
    /// then the recording of the outcomes. Pass an open connection with no transaction on it; the
    /// dispatcher never opens, closes or disposes it. It takes the messages that are eligible, without
    /// waiting for more. With a size of 1 it dispatches one message, and the publisher gets one call at
    /// a time. With a larger one the calls overlap and start in claim order, so the publisher must
    /// allow overlapping calls (<see cref="IMessagePublisher.PublishAsync"/>).
    /// <para>
    /// The claimed messages share one lease token and one publication deadline, three quarters of the
    /// lease. The token is the fence of every outcome: an expired lease that no successor claimed still
    /// records it, and a replaced token counts as a lost claim. A publisher exception, or a publication
    /// past the deadline, is a failure, and the failure policy decides on it. A row whose stored values
    /// no longer form an envelope is dead-lettered without calling the publisher or the policy.
    /// </para>
    /// <para>
    /// Each recording step commits accepted messages together, then records failures in another
    /// transaction, skipping empty groups. After cancellation or the deadline the dispatcher records
    /// known outcomes first. It waits for all remaining calls to end before it records their outcomes.
    /// </para>
    /// <para>
    /// A result accounts for every claimed message with a durable outcome. The token governs the claim
    /// and the publisher. No commit takes it, and completion and failure accounting ignore it. A storage
    /// failure before the claim's commit propagates as the driver threw it, and nothing is claimed. An
    /// exception is not logged; the caller logs it.
    /// </para>
    /// <para>
    /// The call throws an exception of the host's logger or of a telemetry listener once every
    /// outcome is recorded, the first one of several. It then takes precedence over cancellation. A
    /// listener that throws before a message's publication starts prevents that publication, but the
    /// failure of an unreadable row is recorded all the same. With a <paramref name="batchSize"/> above
    /// 1, one that throws when the batch's span starts or its size is measured prevents every
    /// publication, and nothing is recorded. The claims expire with their lease.
    /// </para>
    /// </remarks>
    /// <param name="connection">An open connection to the outbox's database with no transaction on it.
    /// With a <paramref name="batchSize"/> above 1 the publisher must not use it.</param>
    /// <param name="batchSize">The most messages to claim, from 1 through
    /// <see cref="MessagingStorageRules.MaxDispatchBatchSize"/>.</param>
    /// <param name="cancellationToken">Governs the claim and the publisher.</param>
    /// <returns>How many messages have each durable outcome; none when no message could be
    /// claimed.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="batchSize"/> is outside its
    /// limits; nothing is claimed.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled during the claim, and the
    /// publisher is not called: before the claim's commit nothing is claimed, and during it the claim
    /// is committed. Or the token was cancelled before every publication had ended, and it prevented one
    /// or the publisher threw a cancellation or an exception that has a <see cref="DbException"/> in it,
    /// which is the inner exception. No failure is recorded for those messages, and their claims expire
    /// with their lease. The outcomes of the others are recorded.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is current, or the connection
    /// is not open or already has a transaction; nothing is claimed. For a transaction begun as SQL text,
    /// SQLite throws the driver's own exception instead.</exception>
    /// <exception cref="OutboxClaimNotConfirmedException">The claim's commit was not confirmed, also
    /// when the token was cancelled meanwhile; the inner exception is the storage failure. Nothing was
    /// published, and a claim that was written expires with its lease. The exception's
    /// <see cref="OutboxClaimNotConfirmedException.MessageIds"/> holds every message that the claim
    /// selected, in claim order, or is empty when it found none.</exception>
    /// <exception cref="OutboxOutcomeNotConfirmedException">At least one completion or failure record
    /// was not confirmed. This takes precedence over cancellation and over an exception of the host's
    /// logger or of a telemetry listener. It names the unconfirmed writes and counts known outcomes.
    /// A message whose publication was prevented or interrupted appears in neither.</exception>
    /// <exception cref="InvalidDataException">The stored ID of a message that the dispatch would claim
    /// can't be read, which can happen only where the database stores it as text. Nothing is
    /// recorded, so every call that reaches that row throws until it is corrected or
    /// removed.</exception>
    Task<OutboxDispatchResult> DispatchAsync(
        DbConnection connection,
        int batchSize,
        CancellationToken cancellationToken = default
    );
}
