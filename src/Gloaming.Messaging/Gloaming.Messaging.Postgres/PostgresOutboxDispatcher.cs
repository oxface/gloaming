using System.Data;
using System.Data.Common;
using Gloaming.Json;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Postgres;

/// <summary>One-message PostgreSQL dispatch from one outbox table. No transaction is held across
/// transport publication.</summary>
/// <remarks>
/// <see cref="OutboxDispatcher{TStore}"/> holds the dispatch sequence; this class issues its
/// PostgreSQL statements, each step in a ReadCommitted transaction. Construct it directly or
/// register it with
/// <see cref="PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxDispatcher{TStore, TPublisher}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class PostgresOutboxDispatcher<TStore> : OutboxDispatcher<TStore>
{
    private readonly string[]? routeKeys;
    private readonly string table;

    /// <summary>Binds dispatch to one outbox table and publisher without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="PostgresMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, default retry delay and optional route selection. The route
    /// keys are copied here.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <param name="timeProvider">Times the publication deadline; the system provider when null.</param>
    /// <exception cref="ArgumentException">A table name is longer than 63 UTF-8 bytes, or the route
    /// selection is empty or holds a key that <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or the retry delay is
    /// negative.</exception>
    public PostgresOutboxDispatcher(
        StorageTable table,
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? failurePolicy = null,
        ILogger? logger = null,
        TimeProvider? timeProvider = null
    )
        : base(publisher, options, failurePolicy, logger, timeProvider)
    {
        routeKeys = Options.RouteKeys?.ToArray();
        this.table = PostgresSql.Quote(table);
    }

    /// <inheritdoc />
    protected override ValueTask<DbTransaction> BeginTransactionAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

    /// <inheritdoc />
    protected override async Task<RetainedOutgoing?> ClaimAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid leaseToken,
        CancellationToken cancellationToken
    )
    {
        // The stable statement clock can bound the pending index scan; clock_timestamp() is
        // volatile, so an idle claim would read every delayed entry. The statement clock is never
        // ahead of the current time, so it can defer a claim but never take a live lease.
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            WITH candidate AS (
                SELECT message_id FROM {table}
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= statement_timestamp()
                  AND (lease_until IS NULL OR lease_until <= statement_timestamp())
                  {(routeKeys is null ? "" : "AND route_key COLLATE \"C\" = ANY(@routeKeys)")}
                ORDER BY available_at, queued_at, message_id
                FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE {table} AS outgoing
            SET lease_token = @token, lease_until = clock_timestamp() + @duration,
                attempts = outgoing.attempts + 1, revision = outgoing.revision + 1
            FROM candidate WHERE outgoing.message_id = candidate.message_id
            RETURNING outgoing.message_id, route_key, message_name, schema_version, payload, tenant_key,
                      correlation_id, causation_id, trace_parent, trace_state
            """
        );
        PostgresSql.Parameter(command, "token", leaseToken);
        PostgresSql.Parameter(command, "duration", Options.LeaseDuration);
        if (routeKeys is not null)
            PostgresSql.Parameter(command, "routeKeys", routeKeys);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            JsonbRendering.Compact(reader.GetString(4)),
            PostgresSql.Text(reader, 5),
            PostgresSql.Text(reader, 6),
            PostgresSql.Text(reader, 7),
            PostgresSql.Text(reader, 8),
            PostgresSql.Text(reader, 9)
        );
    }

    /// <inheritdoc />
    protected override async Task<bool> CompleteAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken
    )
    {
        // The token is the fence: every claim writes a fresh one, so it still matches only if no
        // successor has claimed the row, whether or not the lease has expired. A token is set only
        // on an undispatched, non-dead-lettered row (ck_outbox_recovery_state). Waiting on a
        // successor's uncommitted claim re-evaluates the predicate on the row it commits.
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {table}
            SET dispatched_at = clock_timestamp(), lease_token = NULL, lease_until = NULL,
                revision = revision + 1
            WHERE message_id = @id AND lease_token = @token
            """
        );
        PostgresSql.Parameter(command, "id", messageId);
        PostgresSql.Parameter(command, "token", leaseToken);
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
    }

    /// <inheritdoc />
    protected override async Task<FailureCounts?> LockFailureCountsAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken
    )
    {
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            SELECT failure_count, failures_since_redrive FROM {table}
            WHERE message_id = @id AND lease_token = @token
            FOR UPDATE
            """
        );
        PostgresSql.Parameter(command, "id", messageId);
        PostgresSql.Parameter(command, "token", leaseToken);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);
        if (!await reader.ReadAsync(CancellationToken.None))
            return null;

        return new FailureCounts(reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <inheritdoc />
    protected override async Task<bool> RecordFailureAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken,
        AccountedFailure failure
    )
    {
        // The row lock keeps the token: a successor's claim skips the locked row.
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = clock_timestamp(), last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter THEN clock_timestamp() ELSE NULL END,
                available_at = CASE WHEN @deadLetter THEN available_at ELSE clock_timestamp() + @delay END,
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token
            """
        );
        PostgresSql.Parameter(command, "id", messageId);
        PostgresSql.Parameter(command, "token", leaseToken);
        PostgresSql.FailureParameters(command, failure);
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
    }
}
