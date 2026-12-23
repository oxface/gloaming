using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging;

/// <summary>One inbox processing step from one inbox table, in the caller's transaction. The step
/// is the same on every database and lives here; each database package derives a sealed processor
/// whose protected steps issue that database's statements.</summary>
/// <remarks>
/// <para>
/// The caller begins the transaction, passes it with the subscription's handler and commits when a
/// result returns. The step locks one delivery, sets a savepoint, calls the handler, then either
/// marks the delivery processed and releases the savepoint (on SQL Server the release does
/// nothing), or rolls back to the savepoint and records the failure. The object holds the options
/// and failure policy and opens no connection.
/// </para>
/// <para>
/// Gloaming's database packages derive this class; it is not a supported extension point, and its
/// protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public abstract partial class InboxProcessor<TStore> : IInboxProcessor<TStore>
{
    private const string Savepoint = "gloaming_inbox_work";

    private readonly InboxProcessingOptions options;
    private readonly IInboxFailurePolicy<TStore>? failurePolicy;
    private readonly ILogger? logger;

    /// <summary>Called by a database package's processor; see the class remarks.</summary>
    /// <param name="options">The default retry delay when there is no failure policy.</param>
    /// <param name="failurePolicy">The consumer's policy for every subscription's handler and
    /// completion failures, or null to retry after <see cref="InboxProcessingOptions.RetryDelay"/>.
    /// It is called after successful rollback to the savepoint, with the subscription key in
    /// <see cref="InboxFailure.SubscriptionKey"/>; unreadable retained envelopes bypass it.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <exception cref="ArgumentOutOfRangeException">The default retry delay is negative.</exception>
    protected InboxProcessor(
        InboxProcessingOptions options,
        IInboxFailurePolicy<TStore>? failurePolicy,
        ILogger? logger
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        MessagingStorageRules.AdmitProcessingOptions(options);

        this.options = options;
        this.failurePolicy = failurePolicy;
        this.logger = logger;
    }

    /// <inheritdoc />
    public async Task<InboxProcessingResult> ProcessNextAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IInboxHandler<TStore> handler,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        ArgumentNullException.ThrowIfNull(handler);
        cancellationToken.ThrowIfCancellationRequested();
        RequireStep(transaction);
        // SqlClient and Microsoft.Data.Sqlite clear the connection of an ended transaction; Npgsql
        // keeps it and refuses the transaction's commands itself.
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The caller's transaction has ended.");

        Guid? selectedMessageId = null;
        bool unreadableEnvelope = false;
        MessagingAttempt? attempt = null;
        try
        {
            // One step locks the delivery and reads its retained envelope as text. Provider
            // failures are not evidence that the envelope is invalid and are not charged.
            var locked = await LockNextAsync(
                connection,
                transaction,
                subscriptionKey,
                cancellationToken
            );
            if (locked is null)
                return InboxProcessingResult.NoWork;

            cancellationToken.ThrowIfCancellationRequested();
            IncomingMessage delivery;
            try
            {
                delivery = locked.Rebuild();
            }
            catch (Exception materializationFailure)
                when (materializationFailure is JsonException or ArgumentException)
            {
                unreadableEnvelope = true;
                selectedMessageId = locked.MessageId;
                attempt = MessagingInstrumentation.StartProcess(locked.MessageId);
                // The same retained values fail again on every selection, so stop the row with
                // a fixed technical code, as the outbox does. Operator retry restarts it.
                await AccountAsync(
                    connection,
                    transaction,
                    subscriptionKey,
                    locked,
                    delivery: null,
                    materializationFailure
                );
                attempt.Fail(materializationFailure);
                // Validation messages can describe retained values; log the identity only.
                if (logger is not null)
                    AttemptFailed(logger, "process", locked.MessageId, null);

                return InboxProcessingResult.FailureRecorded;
            }

            // The delivery lock predates this savepoint, so rollback of local effects retains
            // exclusion through failure accounting. Never schedule through a later transaction.
            await transaction.SaveAsync(Savepoint, cancellationToken);
            selectedMessageId = delivery.MessageId;
            attempt = MessagingInstrumentation.StartProcess(delivery);

            // The caller's token governs the handler. Once its outcome is known, rollback to the
            // savepoint, accounting and completion ignore it: cancelling them cannot undo the
            // outcome and would only make it uncertain.
            try
            {
                await handler.HandleAsync(
                    new InboxDelivery(delivery, transaction),
                    cancellationToken
                );
                // SqlClient runs a command whose transaction has ended in autocommit instead of
                // refusing it, so completion would commit although the handler's work may not have.
                if (transaction.Connection is null)
                    throw new InvalidOperationException(
                        "Inbox handlers must retain the processing step's transaction."
                    );

                if (!await CompleteAsync(connection, transaction, subscriptionKey, locked))
                    throw new DBConcurrencyException(
                        "The locked inbox delivery disappeared or completed outside its supported lifecycle."
                    );

                // A handler that ended this transaction and began another left no such savepoint,
                // although Npgsql and Microsoft.Data.Sqlite can accept the completion there.
                await transaction.ReleaseAsync(Savepoint, CancellationToken.None);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception processingFailure)
            {
                await AccountAsync(
                    connection,
                    transaction,
                    subscriptionKey,
                    locked,
                    delivery,
                    processingFailure
                );

                // The recorded failure is an outcome the caller's commit makes durable: a
                // result, not an exception.
                attempt.Fail(processingFailure);
                if (logger is not null)
                    AttemptFailed(logger, "process", delivery.MessageId, processingFailure);

                return InboxProcessingResult.FailureRecorded;
            }

            attempt.Complete(MessagingCompletion.Processed);
            return InboxProcessingResult.Processed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            attempt?.Cancel();
            // The caller rolls back pending local work.
            throw;
        }
        catch (Exception failure) when (selectedMessageId is Guid messageId)
        {
            attempt?.Fail(failure);
            if (logger is not null)
                AttemptFailed(logger, "process", messageId, unreadableEnvelope ? null : failure);

            throw;
        }
        finally
        {
            attempt?.Dispose();
        }
    }

    /// <summary>Refuses, before any statement, a transaction this database cannot process a step
    /// with: an ambient <c>System.Transactions</c> transaction beside it, or an isolation the
    /// locking depends on. The step has already admitted the subscription key with
    /// <see cref="MessagingStorageRules.AdmitKey"/>.</summary>
    /// <param name="transaction">The caller's transaction.</param>
    /// <exception cref="InvalidOperationException">The transaction is refused.</exception>
    protected abstract void RequireStep(DbTransaction transaction);

    /// <summary>Locks the first eligible delivery of <paramref name="subscriptionKey"/> in queue
    /// order on <paramref name="transaction"/> until the caller's transaction ends: one that is
    /// neither processed nor dead-lettered and is available. Where the database locks rows, the
    /// step skips deliveries other steps hold instead of waiting; a single-writer database waits
    /// for its write lock first. Reads the envelope columns as text, so a retained row that current
    /// admission rejects is still locked and can be dead-lettered.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="subscriptionKey">The receiver's subscription key.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The locked delivery's stored values, or null when none is eligible.</returns>
    protected abstract Task<RetainedIncoming?> LockNextAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        CancellationToken cancellationToken
    );

    /// <summary>Marks the locked delivery processed on <paramref name="transaction"/> and adds one
    /// to its revision, if it is still neither processed nor dead-lettered.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="subscriptionKey">The receiver's subscription key.</param>
    /// <param name="delivery">The locked delivery.</param>
    /// <returns>True when the row changed.</returns>
    protected abstract Task<bool> CompleteAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery
    );

    /// <summary>Records <paramref name="failure"/> for the locked delivery on
    /// <paramref name="transaction"/>, if it is still neither processed nor dead-lettered: adds one
    /// to both failure counts and the revision, retains the code and failure time, then
    /// dead-letters the delivery when the failure has no retry delay or makes it available after
    /// the delay.</summary>
    /// <param name="connection">The transaction's connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="subscriptionKey">The receiver's subscription key.</param>
    /// <param name="delivery">The locked delivery.</param>
    /// <param name="failure">The normalized decision.</param>
    /// <returns>True when the row changed.</returns>
    protected abstract Task<bool> RecordFailureAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery,
        AccountedFailure failure
    );

    // Records the decision under the delivery lock, after rolling back to the savepoint when local
    // work ran (a null delivery ran none). Rollback, the decision and the write ignore the caller's
    // token; any failure among them leaves accounting unconfirmed and keeps the original failure.
    private async Task AccountAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming locked,
        IncomingMessage? delivery,
        Exception failure
    )
    {
        try
        {
            if (delivery is not null)
                await transaction.RollbackAsync(Savepoint, CancellationToken.None);

            var decision = Decide(subscriptionKey, locked, delivery, failure);
            if (
                !await RecordFailureAsync(
                    connection,
                    transaction,
                    subscriptionKey,
                    locked,
                    MessagingFailureRules.Normalize(decision)
                )
            )
                throw new DBConcurrencyException(
                    "The locked inbox delivery left its supported lifecycle before failure accounting."
                );
        }
        catch (Exception accountingFailure)
        {
            throw new InboxFailureAccountingException(
                subscriptionKey,
                locked.ProducerKey,
                locked.MessageId,
                failure,
                accountingFailure
            );
        }
    }

    private InboxFailureDecision Decide(
        string subscriptionKey,
        RetainedIncoming locked,
        IncomingMessage? delivery,
        Exception failure
    )
    {
        if (delivery is null)
            return new InboxFailureDecision.DeadLetter(MessagingFailureCodes.MaterializationFailed);

        return failurePolicy is null
            ? new InboxFailureDecision.RetryAfter(
                options.RetryDelay,
                MessagingFailureCodes.ProcessingFailed
            )
            : failurePolicy.Decide(
                new InboxFailure(
                    subscriptionKey,
                    delivery,
                    failure,
                    checked(locked.FailureCount + 1),
                    checked(locked.FailuresSinceRedrive + 1)
                )
            );
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Message {MessageId} {Operation} attempt failed."
    )]
    private static partial void AttemptFailed(
        ILogger logger,
        string operation,
        Guid messageId,
        Exception? failure
    );
}
