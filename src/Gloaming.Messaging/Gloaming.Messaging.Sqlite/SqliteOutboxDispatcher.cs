using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Sqlite;

/// <summary>One-message SQLite dispatch from one outbox table. No transaction is held across
/// transport publication.</summary>
/// <remarks>
/// <see cref="OutboxDispatcher{TStore}"/> holds the dispatch sequence; this class issues its
/// SQLite statements and claims one message with one <c>UPDATE … RETURNING</c>. Every step is a
/// write transaction on the one database write lock, so dispatchers on one database serialize:
/// run one per database. Construct it directly or register it with
/// <see cref="SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDispatcher{TStore, TPublisher}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqliteOutboxDispatcher<TStore> : OutboxDispatcher<TStore>
{
    private readonly string? routeKeys;
    private readonly string table;

    /// <summary>Binds dispatch to one outbox table and publisher without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="SqliteMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, default retry delay and optional route selection. The route
    /// keys are copied here.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <exception cref="ArgumentException">The route selection is empty or holds a blank key, or a key
    /// with an unpaired UTF-16 surrogate.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or the retry delay is
    /// negative.</exception>
    public SqliteOutboxDispatcher(
        StorageTable table,
        IMessagePublisher publisher,
        OutboxDispatchOptions options,
        IOutboxFailurePolicy<TStore>? failurePolicy = null,
        ILogger? logger = null
    )
        : base(publisher, options, failurePolicy, logger)
    {
        routeKeys = RouteKeys(Options);
        this.table = SqliteSql.Quote(table);
    }

    // The admitted route selection as the claim's json_each argument, or null for every route.
    // Registration calls it too, so a key SQLite would change fails there rather than at the first
    // resolution.
    internal static string? RouteKeys(OutboxDispatchOptions options)
    {
        if (options.RouteKeys is not { } routes)
            return null;

        foreach (string route in routes)
            SqliteSql.RequireText(route, nameof(options));

        return JsonSerializer.Serialize(routes);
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
        DbConnection connection,
        DbTransaction transaction,
        Guid leaseToken,
        CancellationToken cancellationToken
    )
    {
        // One writer at a time, so the oldest eligible row is free: no row lock or skip is needed.
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {table}
            SET lease_token = @token, lease_until = {SqliteSql.Now} + @duration,
                attempts = attempts + 1, revision = revision + 1
            WHERE message_id = (
                SELECT message_id FROM {table}
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqliteSql.Now}
                  AND (lease_until IS NULL OR lease_until <= {SqliteSql.Now})
                  {(
                routeKeys is null
                    ? ""
                    : "AND destination IN (SELECT value FROM json_each(@routeKeys))"
            )}
                ORDER BY available_at, queued_at, message_id
                LIMIT 1
            )
            RETURNING message_id, destination, message_name, schema_version, payload, tenant_key,
                      correlation_id, causation_id, trace_parent, trace_state
            """
        );
        SqliteSql.Parameter(command, "token", leaseToken);
        SqliteSql.Parameter(command, "duration", Options.LeaseDuration);
        if (routeKeys is not null)
            SqliteSql.Parameter(command, "routeKeys", routeKeys);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new(
            SqliteSql.Id(reader, 0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetString(4),
            SqliteSql.Text(reader, 5),
            SqliteSql.Text(reader, 6),
            SqliteSql.Text(reader, 7),
            SqliteSql.Text(reader, 8),
            SqliteSql.Text(reader, 9)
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
        // on an undispatched, non-dead-lettered row (the recovery-state check).
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {table}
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
    protected override async Task<FailureCounts?> LockFailureCountsAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken
    )
    {
        // The write lock taken at BEGIN keeps the token until this transaction ends.
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            SELECT failure_count, failures_since_redrive FROM {table}
            WHERE message_id = @id AND lease_token = @token
            """
        );
        SqliteSql.Parameter(command, "id", messageId);
        SqliteSql.Parameter(command, "token", leaseToken);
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
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {table}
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
