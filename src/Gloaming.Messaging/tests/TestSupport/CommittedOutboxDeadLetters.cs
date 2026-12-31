using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.TestSupport;

// Outbox dead-letter calls, each in its own committed context transaction.
public sealed class CommittedOutboxDeadLetters<TContext>(
    TContext database,
    IOutboxDeadLetters<TContext> letters
)
    where TContext : DbContext
{
    public Task<DeadLetterPage<OutboxDeadLetter>> ListAsync(
        string routeKey,
        DeadLetterQuery query,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction => letters.ListAsync(transaction, routeKey, query, cancellationToken),
            cancellationToken
        );

    public Task<OutboxDeadLetter?> GetAsync(
        string routeKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction => letters.GetAsync(transaction, routeKey, messageId, cancellationToken),
            cancellationToken
        );

    public Task<DeadLetterRedriveResult> RedriveAsync(
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.RedriveAsync(
                    transaction,
                    routeKey,
                    messageId,
                    expectedRevision,
                    cancellationToken
                ),
            cancellationToken
        );

    public Task<DeadLetterDiscardResult> DiscardAsync(
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    ) =>
        database.InTransactionAsync(
            transaction =>
                letters.DiscardAsync(
                    transaction,
                    routeKey,
                    messageId,
                    expectedRevision,
                    cancellationToken
                ),
            cancellationToken
        );
}
