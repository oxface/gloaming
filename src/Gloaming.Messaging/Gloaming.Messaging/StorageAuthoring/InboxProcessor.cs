using System.Data;
using System.Data.Common;
using System.Text.Json;
using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gloaming.Messaging.StorageAuthoring;

/// <summary>Processes one delivery at a time from one inbox table, in the caller's
/// transaction.</summary>
/// <remarks>
/// <para>
/// The caller begins the transaction, passes it with the subscription's handler and commits when a
/// result returns. The step locks one delivery, sets a savepoint, calls the handler, then either
/// marks the delivery processed and releases the savepoint (on SQL Server the release does
/// nothing), or rolls back to the savepoint and records the failure. The object holds the retry
/// delay and failure policy and opens no connection.
/// </para>
/// <para>
/// The step is the same on every database and lives here. Gloaming's database packages derive this
/// class with the statements of their database; it is not a supported extension point, and its
/// protected steps may change in any release together with those packages.
/// </para>
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public abstract class InboxProcessor<TStore> : IInboxProcessor<TStore>
{
    private const string Savepoint = "gloaming_inbox_work";

    private readonly TimeSpan _retryDelay;
    private readonly IInboxFailurePolicy<TStore>? _failurePolicy;
    private readonly ILogger _logger;

    /// <summary>Called by a database package's processor; see the class remarks.</summary>
    /// <param name="retryDelay">Nonnegative delay before a failed delivery is eligible again when
    /// there is no failure policy; zero makes it eligible at once. Other eligible work may proceed
    /// while the delivery waits.</param>
    /// <param name="failurePolicy">The consumer's policy for every subscription's handler and
    /// completion failures, or null to retry after <paramref name="retryDelay"/>. It is called
    /// after successful rollback to the savepoint, with the subscription key in
    /// <see cref="InboxFailure.SubscriptionKey"/>; a delivery whose envelope cannot be rebuilt
    /// bypasses it.</param>
    /// <param name="logger">Records each failure returned as a result, while its activity is
    /// current, and then an exception of the logger itself or of a telemetry listener, or null. A
    /// thrown failure is left to the caller to log.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryDelay"/> is negative.</exception>
    protected InboxProcessor(
        TimeSpan retryDelay,
        IInboxFailurePolicy<TStore>? failurePolicy,
        ILogger? logger
    )
    {
        if (!MessagingFailureRules.AdmitsRetryDelay(retryDelay))
            throw new ArgumentOutOfRangeException(
                nameof(retryDelay),
                retryDelay,
                "Use a nonnegative retry delay."
            );

        _retryDelay = retryDelay;
        _failurePolicy = failurePolicy;
        _logger = logger ?? NullLogger.Instance;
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
        RequireLocking(transaction);

        // One step locks the delivery and reads its stored envelope as text. Database
        // failures are not evidence that the envelope is invalid and are not charged.
        var locked = await DatabaseCancellation.AwaitAndTranslateAsync(
            LockOneAsync(),
            cancellationToken
        );
        return locked is [var next, ..]
            ? await ProcessDeliveryAsync(
                transaction,
                subscriptionKey,
                handler,
                next,
                cancellationToken
            )
            : InboxProcessingResult.NoWork;

        // A store and a driver can throw before they return their task.
        async Task<IReadOnlyList<RetainedIncoming>> LockOneAsync() =>
            await LockAsync(transaction, subscriptionKey, batchSize: 1, cancellationToken);
    }

    // Processes one delivery that the transaction holds, and leaves the transaction to the caller.
    private async Task<InboxProcessingResult> ProcessDeliveryAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IInboxHandler<TStore> handler,
        RetainedIncoming locked,
        CancellationToken cancellationToken
    )
    {
        var diagnostics = new DiagnosticSteps();
        MessagingAttempt? attempt = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            IncomingMessage delivery;
            try
            {
                delivery = locked.Rebuild();
            }
            catch (Exception materializationFailure)
                when (materializationFailure is JsonException or ArgumentException)
            {
                attempt = MessagingInstrumentation.StartProcess(locked.MessageId);
                // A listener can throw when the attempt starts. The failure is still recorded.
                diagnostics.Run(attempt.ThrowStartFault);
                // The same stored values fail again on every selection, so stop the row with
                // a fixed technical code, as the outbox does. Operator redrive restarts it.
                await AccountAsync(
                    transaction,
                    subscriptionKey,
                    locked,
                    delivery: null,
                    materializationFailure
                );
                attempt.Fail(materializationFailure);
                diagnostics.Run(() =>
                    AttemptLog.EnvelopeUnreadable(
                        _logger,
                        "process",
                        locked.MessageId,
                        materializationFailure.GetType().FullName,
                        deadLettered: true
                    )
                );

                return InboxProcessingResult.FailureRecorded;
            }

            // The delivery lock predates this savepoint, so rollback of local effects keeps
            // exclusion through failure accounting. Never schedule through a later transaction.
            await DatabaseCancellation.AwaitAndTranslateAsync(SaveAsync(), cancellationToken);
            attempt = MessagingInstrumentation.StartProcess(delivery);
            // A listener that threw keeps the delivery from the handler.
            attempt.ThrowStartFault();

            // The caller's token governs the handler. Once its outcome is known, rollback to the
            // savepoint, accounting and completion ignore it: cancelling them cannot undo the
            // outcome and would only make it uncertain.
            try
            {
                await DatabaseCancellation.AwaitAndTranslateAsync(
                    HandleAsync(delivery),
                    cancellationToken
                );
                // SqlClient runs a command whose transaction has ended in autocommit instead of
                // refusing it. The provided stores refuse to create one; another store may not.
                if (transaction.Connection is null)
                    throw new InvalidOperationException(
                        "Inbox handlers must retain the processing step's transaction."
                    );

                if (!await CompleteAsync(transaction, subscriptionKey, locked))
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
                    transaction,
                    subscriptionKey,
                    locked,
                    delivery,
                    processingFailure
                );

                // The recorded failure is an outcome the caller's commit makes durable: a
                // result, not an exception.
                attempt.Fail(processingFailure);
                diagnostics.Run(() =>
                    AttemptLog.AttemptFailed(
                        _logger,
                        "process",
                        delivery.MessageId,
                        processingFailure
                    )
                );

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
        catch (Exception failure)
        {
            // Whoever catches a thrown failure logs it; the step logs only what it returns.
            attempt?.Fail(failure);
            throw;
        }
        finally
        {
            diagnostics.Run(() => attempt?.Dispose());
            // A throw makes the caller roll back, which removes the outcome that the step recorded.
            // So a fault changes neither the result nor the exception, and the step logs it.
            foreach (var fault in diagnostics.Faults)
                diagnostics.Run(() =>
                    AttemptLog.DiagnosticFailed(_logger, "process", locked.MessageId, fault)
                );
        }

        // A driver and a handler can throw before they return their task.
        async Task SaveAsync() => await transaction.SaveAsync(Savepoint, cancellationToken);

        async Task HandleAsync(IncomingMessage delivery) =>
            await handler.HandleAsync(new InboxDelivery(delivery, transaction), cancellationToken);
    }

    /// <summary>Refuses, before any statement, a transaction this database cannot process a step
    /// with.</summary>
    /// <remarks>Refused are an ambient <c>System.Transactions</c> transaction beside it and an
    /// isolation the locking depends on. The step has already checked the subscription key with
    /// <see cref="MessagingStorageRules.AdmitKey"/>.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <exception cref="InvalidOperationException">The transaction is refused.</exception>
    protected abstract void RequireLocking(DbTransaction transaction);

    /// <summary>Locks the first eligible deliveries of <paramref name="subscriptionKey"/> in queue
    /// order on <paramref name="transaction"/> until the caller's transaction ends.</summary>
    /// <remarks>
    /// A delivery is eligible when it is neither processed nor dead-lettered and is available.
    /// Where the database locks rows, the step skips deliveries other steps hold instead of
    /// waiting. It keeps no lock on a delivery that it doesn't return, unless another transaction
    /// made that delivery ineligible while the statement ran. A single-writer database waits for
    /// its write lock first. Reads the envelope columns as text, so a stored row that the
    /// envelope's rules now refuse is still locked and can be dead-lettered.
    /// </remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="subscriptionKey">The receiver's subscription key.</param>
    /// <param name="batchSize">The most deliveries to lock, at least 1.</param>
    /// <param name="cancellationToken">The caller's token.</param>
    /// <returns>The stored values of the locked deliveries, in queue order; empty when it locked
    /// none.</returns>
    protected abstract Task<IReadOnlyList<RetainedIncoming>> LockAsync(
        DbTransaction transaction,
        string subscriptionKey,
        int batchSize,
        CancellationToken cancellationToken
    );

    /// <summary>Marks the locked delivery processed on <paramref name="transaction"/>, if it is
    /// still neither processed nor dead-lettered.</summary>
    /// <remarks>Also adds one to the delivery's revision.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="subscriptionKey">The receiver's subscription key.</param>
    /// <param name="delivery">The locked delivery.</param>
    /// <returns>True when the row changed.</returns>
    protected abstract Task<bool> CompleteAsync(
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery
    );

    /// <summary>Records <paramref name="failure"/> for the locked delivery on
    /// <paramref name="transaction"/>, if it is still neither processed nor
    /// dead-lettered.</summary>
    /// <remarks>Adds one to both failure counts and the revision, stores the code and failure time,
    /// then dead-letters the delivery when the failure has no retry delay or makes it available
    /// after the delay.</remarks>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="subscriptionKey">The receiver's subscription key.</param>
    /// <param name="delivery">The locked delivery.</param>
    /// <param name="failure">The normalized decision.</param>
    /// <returns>True when the row changed.</returns>
    protected abstract Task<bool> RecordFailureAsync(
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery,
        AccountedFailure failure
    );

    // Records the decision under the delivery lock, after rolling back to the savepoint when local
    // work ran (a null delivery ran none). Rollback, the decision and the write ignore the caller's
    // token; any failure among them leaves accounting unconfirmed and keeps the original failure.
    private async Task AccountAsync(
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
                accountingFailure,
                retainedEnvelopeUnreadable: delivery is null
            );
        }
    }

    private FailureDecision Decide(
        string subscriptionKey,
        RetainedIncoming locked,
        IncomingMessage? delivery,
        Exception failure
    )
    {
        if (delivery is null)
            return new FailureDecision.DeadLetter(MessagingFailureCodes.MaterializationFailed);

        return _failurePolicy is null
            ? new FailureDecision.RetryAfter(_retryDelay, MessagingFailureCodes.ProcessingFailed)
            : _failurePolicy.Decide(
                new InboxFailure(
                    subscriptionKey,
                    delivery,
                    failure,
                    checked(locked.FailureCount + 1),
                    checked(locked.FailuresSinceRedrive + 1)
                )
            );
    }
}
