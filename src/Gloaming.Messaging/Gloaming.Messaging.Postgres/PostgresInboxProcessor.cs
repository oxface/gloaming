using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Postgres;

/// <summary>One PostgreSQL inbox processing step from one inbox table, in the caller's transaction.</summary>
/// <remarks>
/// The caller begins a ReadCommitted transaction, passes it with the subscription's handler and commits
/// when a result returns. The object holds the table identity, options and policy lookup and opens no
/// connection, so it can be constructed directly or registered with
/// <see cref="PostgresInboxServiceCollectionExtensions.AddPostgresInboxProcessor{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed partial class PostgresInboxProcessor<TStore> : IInboxProcessor<TStore>
{
    private readonly InboxRows storage;
    private readonly InboxProcessingOptions options;
    private readonly Func<string, IInboxFailurePolicy<TStore>?>? failurePolicies;
    private readonly ILogger? logger;

    /// <summary>Binds processing to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="PostgresMessagingSchema.CreateInboxTableSql"/>.</param>
    /// <param name="options">The default retry delay when a subscription has no failure policy.</param>
    /// <param name="failurePolicies">Returns a subscription's failure policy, or null for the default
    /// retry. The lookup receives the subscription key after a handler or completion failure and
    /// successful rollback to the savepoint. Unreadable retained envelopes bypass the lookup.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <exception cref="ArgumentException">A table name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The default retry delay is negative.</exception>
    public PostgresInboxProcessor(
        StorageTable table,
        InboxProcessingOptions options,
        Func<string, IInboxFailurePolicy<TStore>?>? failurePolicies = null,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        storage = new(table);
        this.options = options;
        this.failurePolicies = failurePolicies;
        this.logger = logger;
    }

    internal static void ValidateOptions(InboxProcessingOptions options)
    {
        if (!MessagingFailureRules.AdmitsRetryDelay(options.RetryDelay))
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Use a nonnegative inbox retry delay."
            );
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
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
        ArgumentNullException.ThrowIfNull(handler);
        cancellationToken.ThrowIfCancellationRequested();
        PostgresSql.RequireTransaction(transaction, "Inbox processing", readCommitted: true);

        Guid? selectedMessageId = null;
        bool unreadableEnvelope = false;
        MessagingAttempt? attempt = null;
        try
        {
            // One statement locks the delivery and reads its retained envelope as text. Provider
            // failures are not evidence that the envelope is invalid and are not charged.
            var locked = await storage.LockNextAsync(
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
                delivery = locked.Decode();
            }
            catch (Exception materializationFailure)
                when (materializationFailure is JsonException or ArgumentException)
            {
                unreadableEnvelope = true;
                selectedMessageId = locked.MessageId;
                attempt = MessagingInstrumentation.StartProcess(locked.MessageId);
                // The same retained values fail again on every selection, so stop the row with
                // a fixed technical code, as the outbox does. Operator retry restarts it.
                await RecordFailureAsync(
                    transaction,
                    savepoint: null,
                    subscriptionKey,
                    locked,
                    materializationFailure,
                    () =>
                        new InboxFailureDecision.DeadLetter(
                            MessagingFailureCodes.MaterializationFailed
                        )
                );
                attempt.Fail(materializationFailure);
                // Validation messages can describe retained values; log the identity only.
                if (logger is not null)
                    AttemptFailed(logger, "process", locked.MessageId, null);

                return InboxProcessingResult.FailureRecorded;
            }

            // The delivery lock predates this savepoint, so rollback of local effects retains
            // exclusion through failure accounting. Never schedule through a later transaction.
            const string savepoint = "gloaming_inbox_work";
            await transaction.SaveAsync(savepoint, cancellationToken);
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
                await storage.CompleteAsync(
                    transaction,
                    subscriptionKey,
                    delivery,
                    CancellationToken.None
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception processingFailure)
            {
                await RecordFailureAsync(
                    transaction,
                    savepoint,
                    subscriptionKey,
                    locked,
                    processingFailure,
                    () =>
                    {
                        var policy = failurePolicies?.Invoke(subscriptionKey);
                        return policy?.Decide(
                            new InboxFailure(
                                subscriptionKey,
                                delivery,
                                processingFailure,
                                checked(locked.FailureCount + 1),
                                checked(locked.FailuresSinceRedrive + 1)
                            )
                        )
                            ?? (
                                policy is null
                                    ? new InboxFailureDecision.RetryAfter(
                                        options.RetryDelay,
                                        MessagingFailureCodes.ProcessingFailed
                                    )
                                    : throw new InvalidOperationException(
                                        "An inbox failure policy returned no decision."
                                    )
                            );
                    }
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

    // Records the decision under the delivery lock, after rolling back to the savepoint when
    // local work ran. Rollback, the decision and the write ignore the caller's token; any failure
    // among them leaves accounting unconfirmed and keeps the original failure.
    private async Task RecordFailureAsync(
        DbTransaction transaction,
        string? savepoint,
        string subscriptionKey,
        InboxRows.LockedDelivery locked,
        Exception failure,
        Func<InboxFailureDecision> decide
    )
    {
        try
        {
            if (savepoint is not null)
                await transaction.RollbackAsync(savepoint, CancellationToken.None);

            await storage.RecordFailureAsync(
                transaction,
                subscriptionKey,
                locked,
                decide(),
                CancellationToken.None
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
