using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

internal sealed class PostgresInboxDeadLetters<TDbContext>(TDbContext database)
    : IInboxDeadLetters<TDbContext>
    where TDbContext : DbContext
{
    private readonly PostgresInboxStorage storage = new(database);
    private readonly DeadLetterPager<InboxMessageRecord, InboxDeadLetter> pager = new(
        database,
        "inbox",
        row => new DeadLetterKey<InboxMessageRecord>
        {
            Record = row,
            DeadLetteredAt = row.DeadLetteredAt!.Value,
            MessageId = row.MessageId,
            FailureCode = row.LastFailureCode,
        },
        Metadata,
        item => (item.DeadLetteredAt, item.MessageId)
    );
    private static readonly Expression<Func<InboxMessageRecord, InboxDeadLetter>> Metadata =
        row => new InboxDeadLetter(
            row.SubscriptionKey,
            row.ProducerKey,
            row.MessageId,
            row.ReceiptId,
            row.MessageName,
            row.SchemaVersion,
            row.Revision,
            row.FailureCount,
            row.FailuresSinceRedrive,
            row.ReceivedAt,
            row.DeadLetteredAt!.Value,
            row.LastFailureCode!,
            row.LastFailedAt!.Value,
            row.RedriveCount,
            row.LastRedrivenAt
        );

    public async Task<InboxDeadLetterPage> ListAsync(
        string subscriptionKey,
        string producerKey,
        InboxDeadLetterQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(producerKey);
        ArgumentNullException.ThrowIfNull(query);

        var request = pager.Admit(
            [subscriptionKey, producerKey],
            (query.PageSize, query.FailureCode, query.After)
        );
        cancellationToken.ThrowIfCancellationRequested();
        storage.RequireFreshContext();

        var (items, next) = await pager.ReadAsync(
            DeadLetters(subscriptionKey, producerKey),
            request,
            cancellationToken
        );
        return new(items, next);
    }

    public async Task<InboxDeadLetter?> GetAsync(
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(producerKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        cancellationToken.ThrowIfCancellationRequested();
        storage.RequireFreshContext();

        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var item = await DeadLetters(subscriptionKey, producerKey)
            .Where(row => row.MessageId == messageId)
            .Select(Metadata)
            .SingleOrDefaultAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return item;
    }

    private IQueryable<InboxMessageRecord> DeadLetters(
        string subscriptionKey,
        string producerKey
    ) =>
        database
            .Set<InboxMessageRecord>()
            .AsNoTracking()
            .Where(row =>
                row.SubscriptionKey == subscriptionKey
                && row.ProducerKey == producerKey
                && row.ProcessedAt == null
                && row.DeadLetteredAt != null
            );

    public async Task<InboxRetryResult> RetryAsync(
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(producerKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(expectedReceiptId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        cancellationToken.ThrowIfCancellationRequested();

        storage.RequireFreshContext();
        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await using var command = storage.Command(
            transaction,
            $"""
            UPDATE {storage.Table}
            SET quarantined_at = NULL, available_at = clock_timestamp(), failures_since_redrive = 0,
                revision = revision + 1, redrive_count = redrive_count + 1, last_redriven_at = clock_timestamp()
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND receipt_id = @receipt AND revision = @revision AND processed_at IS NULL AND quarantined_at IS NOT NULL
            """
        );
        PostgresInboxStorage.Parameter(command, "subscription", subscriptionKey);
        PostgresInboxStorage.Parameter(command, "producer", producerKey);
        PostgresInboxStorage.Parameter(command, "id", messageId);
        PostgresInboxStorage.Parameter(command, "receipt", expectedReceiptId);
        PostgresInboxStorage.Parameter(command, "revision", expectedRevision);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed == 1 ? InboxRetryResult.Retried : InboxRetryResult.NotApplied;
    }
}
