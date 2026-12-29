using System.Data;
using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Json;
using Gloaming.Messaging.StorageAuthoring;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Postgres;

/// <summary>Claims messages from one PostgreSQL outbox, calls the publisher after the claim
/// commits and commits the outcomes.</summary>
/// <remarks>
/// <see cref="OutboxDispatcher{TStore}"/> holds the dispatch sequence; this class issues its
/// PostgreSQL statements, each step in a ReadCommitted transaction. Construct it directly or
/// register it with
/// <see cref="PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxDispatcher{TStore, TPublisher}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class PostgresOutboxDispatcher<TStore> : OutboxDispatcher<TStore>
{
    private readonly string[]? _routeKeys;
    private readonly string _table;

    /// <summary>Binds dispatch to one outbox table and publisher without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="PostgresMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, the default retry delay and the routes to claim.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failure returned as a result, while its activity is
    /// current, or null. A thrown failure is left to the caller to log.</param>
    /// <param name="timeProvider">Times the publication deadline; the system provider when null.</param>
    /// <exception cref="ArgumentException">A table name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or is longer than
    /// <see cref="MessagingStorageRules.MaxLeaseDuration"/>, or the retry delay is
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
        _routeKeys = Options.Routes is OutboxRoutes.Only only ? [.. only.RouteKeys] : null;
        _table = PostgresSql.Quote(table);
    }

    /// <inheritdoc />
    protected override ValueTask<DbTransaction> BeginTransactionAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

    /// <inheritdoc />
    protected override async Task<RetainedOutgoing?> ClaimAsync(
        DbTransaction transaction,
        Guid leaseToken,
        CancellationToken cancellationToken
    )
    {
        var rows = await ReadClaimAsync(
            transaction,
            $"WITH {CandidatesSql(1)} {LeaseSql}",
            leaseToken,
            cancellationToken
        );
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<RetainedOutgoing>> ClaimBatchAsync(
        DbTransaction transaction,
        Guid leaseToken,
        int batchSize,
        CancellationToken cancellationToken
    ) =>
        // RETURNING promises no order, so the outer query restores the queue's.
        await ReadClaimAsync(
            transaction,
            $"""
            WITH {CandidatesSql(batchSize)}, claimed AS (
                {LeaseSql}
            )
            SELECT * FROM claimed ORDER BY available_at, queued_at, message_id
            """,
            leaseToken,
            cancellationToken
        );

    /// <inheritdoc />
    protected override async Task<bool> CompleteAsync(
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
            transaction,
            $"""
            UPDATE {_table}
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
    protected override async Task<IReadOnlySet<Guid>> CompleteBatchAsync(
        DbTransaction transaction,
        IReadOnlyList<Guid> messageIds,
        Guid leaseToken
    )
    {
        // Fenced as one completion is. PostgreSQL keeps the lock on a row that a statement waited
        // for, also when it then passes the row over because a successor's claim replaced the
        // token. So the rows are locked in the order of their IDs, in which the dispatcher records
        // failures too. A retry changes the claim's order but not this one, so batches can't wait
        // in a cycle.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            WITH held AS (
                SELECT message_id FROM {_table}
                WHERE message_id = ANY(@ids) AND lease_token = @token
                ORDER BY message_id
                FOR UPDATE
            )
            UPDATE {_table} AS outgoing
            SET dispatched_at = clock_timestamp(), lease_token = NULL, lease_until = NULL,
                revision = outgoing.revision + 1
            FROM held WHERE outgoing.message_id = held.message_id
            RETURNING outgoing.message_id
            """
        );
        PostgresSql.Parameter(command, "ids", messageIds.ToArray());
        PostgresSql.Parameter(command, "token", leaseToken);
        var completed = await DriverRows.ReadAsync(
            command,
            reader => reader.GetGuid(0),
            CancellationToken.None
        );
        return completed.ToHashSet();
    }

    /// <inheritdoc />
    protected override async Task<bool> RecordFailureAsync(
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken,
        AccountedFailure failure
    )
    {
        // Fenced by the token alone, as completion is. statement_timestamp() gives the row one
        // failure time; clock_timestamp() is read again at each reference.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            UPDATE {_table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = statement_timestamp(), last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter THEN statement_timestamp() ELSE NULL END,
                available_at = CASE WHEN @deadLetter THEN available_at ELSE statement_timestamp() + @delay END,
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token
            """
        );
        PostgresSql.Parameter(command, "id", messageId);
        PostgresSql.Parameter(command, "token", leaseToken);
        PostgresSql.FailureParameters(command, failure);
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
    }

    // The first eligible messages in queue order, locked. The size is part of the text because
    // PostgreSQL can't estimate a LIMIT that is a parameter of a generic plan; the dispatcher has
    // admitted it.
    //
    // The stable statement clock can bound the pending index scan; clock_timestamp() is volatile,
    // so an idle claim would read every delayed entry. The statement clock is never ahead of the
    // current time, so it can defer a claim but never take a live lease. The new lease starts at
    // the same instant.
    private string CandidatesSql(int size) => $"""
        candidate AS (
            SELECT message_id FROM {_table}
            WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= statement_timestamp()
              AND (lease_until IS NULL OR lease_until <= statement_timestamp())
              {(_routeKeys is null ? "" : "AND route_key = ANY(@routeKeys)")}
            ORDER BY available_at, queued_at, message_id
            FOR UPDATE SKIP LOCKED LIMIT {size}
        )
        """;

    // Leases the candidates and returns the rows as ReadClaimAsync reads them, then the columns of
    // the queue's order.
    private string LeaseSql => $"""
        UPDATE {_table} AS outgoing
        SET lease_token = @token, lease_until = statement_timestamp() + @duration,
            attempts = outgoing.attempts + 1, revision = outgoing.revision + 1
        FROM candidate WHERE outgoing.message_id = candidate.message_id
        RETURNING outgoing.message_id, route_key, message_name, schema_version, payload, tenant_key,
                  correlation_id, causation_id, trace_parent, trace_state,
                  failure_count, failures_since_redrive, available_at, queued_at
        """;

    private async Task<IReadOnlyList<RetainedOutgoing>> ReadClaimAsync(
        DbTransaction transaction,
        string sql,
        Guid leaseToken,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(transaction, sql);
        PostgresSql.Parameter(command, "token", leaseToken);
        PostgresSql.Parameter(command, "duration", Options.LeaseDuration);
        if (_routeKeys is not null)
            PostgresSql.Parameter(command, "routeKeys", _routeKeys);

        return await DriverRows.ReadAsync(
            command,
            reader => new RetainedOutgoing(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                JsonText.Compact(reader.GetString(4)),
                PostgresSql.Text(reader, 5),
                PostgresSql.Text(reader, 6),
                PostgresSql.Text(reader, 7),
                PostgresSql.Text(reader, 8),
                PostgresSql.Text(reader, 9),
                reader.GetInt64(10),
                reader.GetInt64(11)
            ),
            cancellationToken
        );
    }
}
