using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

internal sealed partial class PostgresInboxProcessor<TDbContext>(
    TDbContext database,
    IServiceProvider services,
    InboxProcessingOptions options,
    ILogger<PostgresInboxProcessor<TDbContext>>? logger = null
) : IInboxProcessor<TDbContext>
    where TDbContext : DbContext
{
    private readonly PostgresInboxStorage storage = new(database);

    public async Task<InboxProcessingResult> ProcessNextAsync(
        string subscriptionKey,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
        cancellationToken.ThrowIfCancellationRequested();

        storage.RequireFreshContext();

        var handler = services.GetRequiredKeyedService<IInboxHandler<TDbContext>>(subscriptionKey);
        Guid? selectedMessageId = null;
        bool unreadableEnvelope = false;
        MessagingAttempt? attempt = null;
        try
        {
            await using var transaction = await database.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted,
                cancellationToken
            );
            var locked = await storage.LockNextAsync(
                transaction,
                subscriptionKey,
                cancellationToken
            );
            if (locked is null)
                return InboxProcessingResult.NoWork;

            // The delivery lock predates this savepoint, so rollback of local effects retains
            // exclusion through failure accounting. Never schedule through a later transaction.
            const string savepoint = "gloaming_inbox_work";
            await transaction.CreateSavepointAsync(savepoint, cancellationToken);
            // Provider failures are not evidence that the retained envelope is invalid.
            var envelope = await storage.ReadLockedAsync(
                transaction,
                subscriptionKey,
                locked,
                cancellationToken
            );
            cancellationToken.ThrowIfCancellationRequested();
            IncomingMessage delivery;
            try
            {
                delivery = envelope.Decode(locked);
            }
            catch (Exception materializationFailure)
                when (materializationFailure is JsonException or ArgumentException)
            {
                unreadableEnvelope = true;
                selectedMessageId = locked.MessageId;
                attempt = MessagingInstrumentation.StartProcess(locked.MessageId);
                // No delivery exists for the ordinary policy path. Use the same keyed policy
                // with identity and counts only, while retaining the original lock.
                try
                {
                    await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                    var policy = services.GetKeyedService<IInboxFailurePolicy<TDbContext>>(
                        subscriptionKey
                    );
                    var decision = policy is null
                        ? new InboxFailureDecision.DeadLetter(
                            MessagingFailureCodes.MaterializationFailed
                        )
                        : policy.DecideMaterializationFailure(
                            new InboxMaterializationFailure(
                                subscriptionKey,
                                locked.ProducerKey,
                                locked.MessageId,
                                materializationFailure,
                                checked(locked.FailureCount + 1),
                                checked(locked.FailuresSinceRedrive + 1)
                            )
                        );
                    await storage.RecordFailureAsync(
                        transaction,
                        subscriptionKey,
                        locked,
                        decision,
                        CancellationToken.None
                    );
                    await transaction.CommitAsync(CancellationToken.None);
                }
                catch (Exception recoveryFailure)
                {
                    throw new InboxFailureAccountingException(
                        subscriptionKey,
                        locked.ProducerKey,
                        locked.MessageId,
                        materializationFailure,
                        recoveryFailure
                    );
                }

                attempt.Fail(materializationFailure);
                // Validation messages can describe retained values; log the identity only.
                if (logger is not null)
                    AttemptFailed(logger, "process", locked.MessageId, null);

                return InboxProcessingResult.FailureRecorded;
            }

            selectedMessageId = delivery.MessageId;
            attempt = MessagingInstrumentation.StartProcess(delivery);

            // The caller's token governs the handler and its save. Once that outcome is known,
            // accounting, completion and their commit ignore it: cancelling them cannot undo
            // the outcome and would only make it uncertain.
            try
            {
                await handler.HandleAsync(delivery, cancellationToken);
                // Rollback under cancellation must not depend on EF or Npgsql observing the token.
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(transaction, database.Database.CurrentTransaction))
                    throw new InvalidOperationException(
                        "Inbox handlers must retain the processor's native transaction."
                    );

                await database.SaveChangesAsync(cancellationToken);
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
                try
                {
                    await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                    // Failed tracked proposals are discarded with the scope, never saved again.
                    var policy = services.GetKeyedService<IInboxFailurePolicy<TDbContext>>(
                        subscriptionKey
                    );
                    var decision = policy?.Decide(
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
                    await storage.RecordFailureAsync(
                        transaction,
                        subscriptionKey,
                        locked,
                        decision,
                        CancellationToken.None
                    );
                    await transaction.CommitAsync(CancellationToken.None);
                }
                catch (Exception recoveryFailure)
                {
                    throw new InboxFailureAccountingException(
                        subscriptionKey,
                        delivery.ProducerKey,
                        delivery.MessageId,
                        processingFailure,
                        recoveryFailure
                    );
                }

                // The recorded failure is a durable outcome: a result, not an exception.
                attempt.Fail(processingFailure);
                if (logger is not null)
                    AttemptFailed(logger, "process", delivery.MessageId, processingFailure);

                return InboxProcessingResult.FailureRecorded;
            }

            // Commit errors are ambiguous. They must never trigger a compensating failure write.
            await transaction.CommitAsync(CancellationToken.None);
            attempt.Complete(MessagingCompletion.Processed);
            return InboxProcessingResult.Processed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            attempt?.Cancel();
            // Disposal rolls back pending local work. A commit response can still be ambiguous.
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
