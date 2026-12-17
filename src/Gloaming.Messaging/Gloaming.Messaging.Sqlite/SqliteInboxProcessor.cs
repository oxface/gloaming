using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Sqlite;

/// <summary>One SQLite inbox processing step from one inbox table, in the caller's transaction.</summary>
/// <remarks>
/// The step's first statement takes the database write lock, so the caller's transaction holds the
/// delivery as the only writer through the handler, completion and the caller's commit; every other
/// writer on the database, business writes included, waits up to its connection's busy timeout. Keep
/// handlers short. The caller begins the transaction, passes it with the subscription's handler and
/// commits when a result returns. The object holds the table identity, options and policy lookup and
/// opens no connection, so it can be constructed directly or registered with
/// <see cref="SqliteInboxServiceCollectionExtensions.AddSqliteInboxProcessor{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed partial class SqliteInboxProcessor<TStore> : IInboxProcessor<TStore>
{
    private readonly SqliteInboxRows storage;
    private readonly InboxProcessingOptions options;
    private readonly Func<string, IInboxFailurePolicy<TStore>?>? failurePolicies;
    private readonly ILogger? logger;

    /// <summary>Binds processing to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="SqliteMessagingSchema.CreateInboxTableSql"/>.</param>
    /// <param name="options">The default retry delay when a subscription has no failure policy.</param>
    /// <param name="failurePolicies">Returns a subscription's failure policy, or null for the default
    /// retry. The lookup receives the subscription key after a handler or completion failure and
    /// successful rollback to the savepoint. Unreadable retained envelopes bypass the lookup.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <exception cref="ArgumentOutOfRangeException">The default retry delay is negative.</exception>
    public SqliteInboxProcessor(
        StorageTable table,
        InboxProcessingOptions options,
        Func<string, IInboxFailurePolicy<TStore>?>? failurePolicies = null,
        ILogger? logger = null
    )
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(options);
        MessagingStorageRules.AdmitProcessingOptions(options);

        storage = new(table);
        this.options = options;
        this.failurePolicies = failurePolicies;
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
        SqliteSql.RequireKey(subscriptionKey);
        ArgumentNullException.ThrowIfNull(handler);
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, "Inbox processing");

        Guid? selectedMessageId = null;
        bool unreadableEnvelope = false;
        MessagingAttempt? attempt = null;
        try
        {
            // The write lock, then one statement reads the delivery's retained envelope as text.
            // Provider failures are not evidence that the envelope is invalid and are not charged.
            var selected = await storage.SelectNextAsync(
                transaction,
                subscriptionKey,
                cancellationToken
            );
            if (selected is null)
                return InboxProcessingResult.NoWork;

            cancellationToken.ThrowIfCancellationRequested();
            IncomingMessage delivery;
            try
            {
                delivery = selected.Decode();
            }
            catch (Exception materializationFailure)
                when (materializationFailure is JsonException or ArgumentException)
            {
                unreadableEnvelope = true;
                selectedMessageId = selected.MessageId;
                attempt = MessagingInstrumentation.StartProcess(selected.MessageId);
                // The same retained values fail again on every selection, so stop the row with
                // a fixed technical code, as the outbox does. Operator retry restarts it.
                await RecordFailureAsync(
                    transaction,
                    savepoint: null,
                    subscriptionKey,
                    selected,
                    materializationFailure,
                    () =>
                        new InboxFailureDecision.DeadLetter(
                            MessagingFailureCodes.MaterializationFailed
                        )
                );
                attempt.Fail(materializationFailure);
                // Validation messages can describe retained values; log the identity only.
                if (logger is not null)
                    AttemptFailed(logger, "process", selected.MessageId, null);

                return InboxProcessingResult.FailureRecorded;
            }

            // The write lock predates this savepoint, so rollback of local effects keeps the
            // delivery exclusive through failure accounting.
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
                    selected,
                    processingFailure,
                    () =>
                    {
                        var policy = failurePolicies?.Invoke(subscriptionKey);
                        return policy?.Decide(
                            new InboxFailure(
                                subscriptionKey,
                                delivery,
                                processingFailure,
                                checked(selected.FailureCount + 1),
                                checked(selected.FailuresSinceRedrive + 1)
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

    // Records the decision under the write lock, after rolling back to the savepoint when local
    // work ran. Rollback, the decision and the write ignore the caller's token; any failure among
    // them leaves accounting unconfirmed and keeps the original failure.
    private async Task RecordFailureAsync(
        DbTransaction transaction,
        string? savepoint,
        string subscriptionKey,
        SqliteInboxRows.SelectedDelivery selected,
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
                selected,
                decide(),
                CancellationToken.None
            );
        }
        catch (Exception accountingFailure)
        {
            throw new InboxFailureAccountingException(
                subscriptionKey,
                selected.ProducerKey,
                selected.MessageId,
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
