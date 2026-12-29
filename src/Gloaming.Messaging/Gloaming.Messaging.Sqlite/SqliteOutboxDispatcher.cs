using System.Data;
using System.Data.Common;
using System.Text.Json;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Messaging.StorageAuthoring;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Sqlite;

/// <summary>Claims messages from one SQLite outbox, calls the publisher after the claim
/// commits and commits the outcomes.</summary>
/// <remarks>
/// <see cref="OutboxDispatcher{TStore}"/> holds the dispatch sequence; this class issues its
/// SQLite statements and claims one message, or a batch, with one <c>UPDATE … RETURNING</c>. Every
/// step is a write transaction on the one database write lock, so dispatchers on one database
/// serialize: run one per database. Construct it directly or register it with
/// <see cref="SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDispatcher{TStore, TPublisher}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqliteOutboxDispatcher<TStore> : OutboxDispatcher<TStore>
{
    private readonly string? _routeKeys;
    private readonly string _table;

    /// <summary>Binds dispatch to one outbox table and publisher without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="SqliteMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, the default retry delay and the routes to claim.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failure returned as a result, while its activity is
    /// current, or null. A thrown failure is left to the caller to log.</param>
    /// <param name="timeProvider">Times the publication deadline; the system provider when null.</param>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or is longer than
    /// <see cref="MessagingStorageRules.MaxLeaseDuration"/>, or the retry delay is
    /// negative.</exception>
    public SqliteOutboxDispatcher(
        StorageTable table,
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? failurePolicy = null,
        ILogger? logger = null,
        TimeProvider? timeProvider = null
    )
        : base(publisher, options, failurePolicy, logger, timeProvider)
    {
        _routeKeys = Options.Routes is OutboxRoutes.Only only
            ? JsonSerializer.Serialize(only.RouteKeys)
            : null;
        _table = SqliteSql.Quote(table);
    }

    // Microsoft.Data.Sqlite begins every transaction IMMEDIATE unless it is asked to defer, so each
    // step holds the database write lock from BEGIN, before it reads.
    /// <inheritdoc />
    protected override ValueTask<DbTransaction> BeginTransactionAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

    /// <inheritdoc />
    protected override async Task<RetainedOutgoing?> ClaimAsync(
        DbTransaction transaction,
        Guid leaseToken,
        CancellationToken cancellationToken
    ) =>
        await ClaimBatchAsync(transaction, leaseToken, 1, cancellationToken) is [var next]
            ? next
            : null;

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<RetainedOutgoing>> ClaimBatchAsync(
        DbTransaction transaction,
        Guid leaseToken,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        // One writer at a time, so the oldest eligible rows are free: no row lock or skip is
        // needed. SQLite gives a new row the highest rowid, so rows of one millisecond are claimed
        // in the order they were written. The pending index ends in the rowid, as every index does.
        //
        // The size is a number in the text; the dispatcher has admitted it.
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {_table}
            SET lease_token = @token, lease_until = {SqliteSql.Now} + @duration,
                attempts = attempts + 1, revision = revision + 1
            WHERE message_id IN (
                SELECT message_id FROM {_table}
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqliteSql.Now}
                  AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now})
                  {(
                _routeKeys is null
                    ? ""
                    : "AND route_key IN (SELECT value FROM json_each(@routeKeys))"
            )}
                ORDER BY available_at, queued_at, rowid
                LIMIT {batchSize}
            )
            RETURNING message_id, route_key, message_name, schema_version, payload, tenant_key,
                      correlation_id, causation_id, trace_parent, trace_state,
                      failure_count, failures_since_redrive, available_at, queued_at, rowid
            """
        );
        SqliteSql.Parameter(command, "token", leaseToken);
        SqliteSql.Parameter(command, "duration", Options.LeaseDuration);
        if (_routeKeys is not null)
            SqliteSql.Parameter(command, "routeKeys", _routeKeys);

        await using var reader = await DatabaseCancellation.ExecuteReaderAsync(
            command,
            cancellationToken
        );
        List<(RetainedOutgoing Message, (long, long, long) Place)> claimed = [];
        while (await DatabaseCancellation.ReadAsync(reader, cancellationToken))
            claimed.Add(
                (
                    new(
                        SqliteSql.Id(reader, 0, _table),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetInt32(3),
                        reader.GetString(4),
                        SqliteSql.Text(reader, 5),
                        SqliteSql.Text(reader, 6),
                        SqliteSql.Text(reader, 7),
                        SqliteSql.Text(reader, 8),
                        SqliteSql.Text(reader, 9),
                        reader.GetInt64(10),
                        reader.GetInt64(11)
                    ),
                    (reader.GetInt64(12), reader.GetInt64(13), reader.GetInt64(14))
                )
            );

        // RETURNING promises no order.
        return [.. claimed.OrderBy(row => row.Place).Select(row => row.Message)];
    }

    /// <inheritdoc />
    protected override async Task<bool> CompleteAsync(
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken
    )
    {
        // The token is the fence: every claim writes a fresh one, so it still matches only if no
        // successor has claimed the row, whether or not the lease has expired. A token is set only
        // on an undispatched, non-dead-lettered row (the recovery-state check).
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {_table}
            SET dispatched_at = {SqliteSql.Now}, lease_token = NULL, lease_until = NULL,
                revision = revision + 1
            WHERE message_id = @id AND lease_token = @token
            """
        );
        SqliteSql.Parameter(command, "id", messageId);
        SqliteSql.Parameter(command, "token", leaseToken);
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlySet<Guid>> CompleteBatchAsync(
        DbTransaction transaction,
        IReadOnlyList<Guid> messageIds,
        Guid leaseToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {_table}
            SET dispatched_at = {SqliteSql.Now}, lease_token = NULL, lease_until = NULL,
                revision = revision + 1
            WHERE message_id IN (SELECT value FROM json_each(@ids)) AND lease_token = @token
            RETURNING message_id
            """
        );
        SqliteSql.Parameter(
            command,
            "ids",
            JsonSerializer.Serialize(messageIds.Select(SqliteSql.Id))
        );
        SqliteSql.Parameter(command, "token", leaseToken);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);
        HashSet<Guid> completed = [];
        while (await reader.ReadAsync(CancellationToken.None))
            completed.Add(SqliteSql.Id(reader, 0, _table));

        return completed;
    }

    /// <inheritdoc />
    protected override async Task<bool> RecordFailureAsync(
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken,
        AccountedFailure failure
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {_table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqliteSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter THEN {SqliteSql.Now} ELSE NULL END,
                available_at = CASE WHEN @deadLetter THEN available_at ELSE {SqliteSql.Now} + @delay END,
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token
            """
        );
        SqliteSql.Parameter(command, "id", messageId);
        SqliteSql.Parameter(command, "token", leaseToken);
        SqliteSql.FailureParameters(command, failure);
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
    }
}
