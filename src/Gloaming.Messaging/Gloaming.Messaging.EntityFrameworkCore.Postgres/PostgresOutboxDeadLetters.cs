using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

internal sealed class PostgresOutboxDeadLetters<TDbContext>(TDbContext database)
    : IOutboxDeadLetters<TDbContext>
    where TDbContext : DbContext
{
    private readonly PostgresOutboxStorage storage = new(database);
    private readonly DeadLetterPager<OutboxMessageRecord, OutboxDeadLetter> pager = new(
        database,
        "outbox",
        row => new DeadLetterKey<OutboxMessageRecord>
        {
            Record = row,
            DeadLetteredAt = row.DeadLetteredAt!.Value,
            MessageId = row.MessageId,
            FailureCode = row.LastFailureCode,
        },
        Metadata,
        item => (item.DeadLetteredAt, item.MessageId)
    );
    private static readonly Expression<Func<OutboxMessageRecord, OutboxDeadLetter>> Metadata =
        row => new OutboxDeadLetter(
            row.MessageId,
            row.RouteKey,
            row.MessageName,
            row.SchemaVersion,
            row.Revision,
            row.Attempts,
            row.FailureCount,
            row.FailuresSinceRedrive,
            row.QueuedAt,
            row.DeadLetteredAt!.Value,
            row.LastFailureCode!,
            row.LastFailedAt!.Value,
            row.RedriveCount,
            row.LastRedrivenAt
        );

    public async Task<OutboxDeadLetterPage> ListAsync(
        string routeKey,
        OutboxDeadLetterQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);
        ArgumentNullException.ThrowIfNull(query);

        var request = pager.Admit([routeKey], (query.PageSize, query.FailureCode, query.After));
        cancellationToken.ThrowIfCancellationRequested();
        storage.RequireFreshContext();

        var (items, next) = await pager.ReadAsync(
            DeadLetters(routeKey),
            request,
            cancellationToken
        );
        return new(items, next);
    }

    public async Task<OutboxDeadLetter?> GetAsync(
        string routeKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        cancellationToken.ThrowIfCancellationRequested();
        storage.RequireFreshContext();

        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var item = await DeadLetters(routeKey)
            .Where(row => row.MessageId == messageId)
            .Select(Metadata)
            .SingleOrDefaultAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return item;
    }

    private IQueryable<OutboxMessageRecord> DeadLetters(string routeKey) =>
        database
            .Set<OutboxMessageRecord>()
            .AsNoTracking()
            .Where(row =>
                row.RouteKey == routeKey && row.DispatchedAt == null && row.DeadLetteredAt != null
            );

    public async Task<OutboxRetryResult> RetryAsync(
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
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
            SET dead_lettered_at = NULL, available_at = clock_timestamp(), failures_since_redrive = 0,
                revision = revision + 1, redrive_count = redrive_count + 1, last_redriven_at = clock_timestamp()
            WHERE destination = @route AND message_id = @id AND revision = @revision
                AND dispatched_at IS NULL AND dead_lettered_at IS NOT NULL
                AND lease_token IS NULL AND lease_until IS NULL
            """
        );
        PostgresOutboxStorage.Parameter(command, "route", routeKey);
        PostgresOutboxStorage.Parameter(command, "id", messageId);
        PostgresOutboxStorage.Parameter(command, "revision", expectedRevision);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed == 1 ? OutboxRetryResult.Retried : OutboxRetryResult.NotApplied;
    }
}
