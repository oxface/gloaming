using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.TestSupport;

// Inbox dead-letter calls, each in its own committed context transaction.
public sealed class CommittedInboxDeadLetters<TContext>(
    TContext database,
    IInboxDeadLetters<TContext> letters
)
    where TContext : DbContext
{
    public Task<DeadLetterPage<InboxDeadLetter>> ListAsync(
        string subscriptionKey,
        string producerKey,
        DeadLetterQuery query,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.ListAsync(
                    transaction,
                    subscriptionKey,
                    producerKey,
                    query,
                    cancellationToken
                ),
            cancellationToken
        );

    public Task<InboxDeadLetter?> GetAsync(
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.GetAsync(
                    transaction,
                    subscriptionKey,
                    producerKey,
                    messageId,
                    cancellationToken
                ),
            cancellationToken
        );

    public Task<DeadLetterRedriveResult> RedriveAsync(
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.RedriveAsync(
                    transaction,
                    subscriptionKey,
                    producerKey,
                    messageId,
                    expectedReceiptId,
                    expectedRevision,
                    cancellationToken
                ),
            cancellationToken
        );

    public Task<DeadLetterDiscardResult> DiscardAsync(
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.DiscardAsync(
                    transaction,
                    subscriptionKey,
                    producerKey,
                    messageId,
                    expectedReceiptId,
                    expectedRevision,
                    cancellationToken
                ),
            cancellationToken
        );
}
