using System.Data.Common;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Reads use EF LINQ through the context, so they run in the context's own transaction and respect
// its query filters; retry is SQL on the caller's transaction. The caller commits.
internal sealed class PostgresOutboxDeadLetters<TDbContext>(TDbContext database)
    : IOutboxDeadLetters<TDbContext>
    where TDbContext : DbContext
{
    private const string Operation = "Outbox dead-letter operations";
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
        DbTransaction transaction,
        string routeKey,
        OutboxDeadLetterQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);
        ArgumentNullException.ThrowIfNull(query);

        var request = pager.Admit([routeKey], (query.PageSize, query.FailureCode, query.After));
        cancellationToken.ThrowIfCancellationRequested();
        storage.RequireContextTransaction(transaction, Operation);

        var (items, next) = await pager.ReadAsync(
            DeadLetters(routeKey),
            request,
            cancellationToken
        );
        return new(items, next);
    }

    public async Task<OutboxDeadLetter?> GetAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        cancellationToken.ThrowIfCancellationRequested();
        storage.RequireContextTransaction(transaction, Operation);

        return await DeadLetters(routeKey)
            .Where(row => row.MessageId == messageId)
            .Select(Metadata)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private IQueryable<OutboxMessageRecord> DeadLetters(string routeKey) =>
        database
            .Set<OutboxMessageRecord>()
            .AsNoTracking()
            .Where(row =>
                row.RouteKey == routeKey && row.DispatchedAt == null && row.DeadLetteredAt != null
            );

    public async Task<OutboxRetryResult> RetryAsync(
        DbTransaction transaction,
        string routeKey,
        Guid messageId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        cancellationToken.ThrowIfCancellationRequested();
        PostgresCommands.RequireTransaction(transaction, Operation, readCommitted: false);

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
        PostgresCommands.Parameter(command, "route", routeKey);
        PostgresCommands.Parameter(command, "id", messageId);
        PostgresCommands.Parameter(command, "revision", expectedRevision);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        return changed == 1 ? OutboxRetryResult.Retried : OutboxRetryResult.NotApplied;
    }
}
