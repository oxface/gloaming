using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL due intents in one table, released into one outbox table, on the caller's
/// transaction.</summary>
/// <remarks>
/// <see cref="DueIntents{TStore}"/> holds the admission and decisions; this class issues the
/// PostgreSQL statements. Staging accepts any isolation; suppression and release require
/// ReadCommitted, because they decide on what a transaction they waited for committed. The object
/// holds only the table identities and opens no connection, so it can be constructed directly or
/// registered with
/// <see cref="PostgresDueIntentServiceCollectionExtensions.AddPostgresDueIntents{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class PostgresDueIntents<TStore> : DueIntents<TStore>
{
    private readonly string _table;
    private readonly string _outbox;

    /// <summary>Binds the operations to their tables without opening a connection.</summary>
    /// <param name="table">The due-intent table, created from
    /// <see cref="PostgresMessagingSchema.CreateDueIntentTableSql"/>.</param>
    /// <param name="outbox">The module's outbox table in the same database, created from
    /// <see cref="PostgresMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a staged payload can
    /// have.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> is not
    /// positive.</exception>
    public PostgresDueIntents(
        StorageTable table,
        StorageTable outbox,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes
    )
        : base(maximumPayloadBytes)
    {
        _table = PostgresSql.Quote(table);
        _outbox = PostgresSql.Quote(outbox);
    }

    /// <inheritdoc />
    protected override void RequireLocking(DbTransaction transaction) =>
        PostgresSql.RequireTransaction(
            transaction,
            "Due-intent suppression or release",
            readCommitted: true
        );

    /// <inheritdoc />
    protected override async Task InsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        DueIntentKey key,
        DateTimeOffset dueAt,
        OutgoingMessage message,
        CancellationToken cancellationToken
    )
    {
        PostgresSql.RequireTransaction(transaction, "Due-intent staging", readCommitted: false);

        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            INSERT INTO {_table}
              (scope_key, schedule_id, occurrence_id, due_at, state, message_id, route_key,
               message_name, schema_version, payload, tenant_key, correlation_id, causation_id,
               trace_parent, trace_state)
            VALUES (@scope, @schedule, @occurrence, @dueAt, 1, @id, @route,
                    @name, @schema, CAST(@payload AS jsonb), @tenant, @correlation, @causation,
                    @traceParent, @traceState)
            """
        );
        KeyParameters(command, key);
        PostgresSql.Parameter(command, "dueAt", dueAt);
        PostgresSql.EnvelopeParameters(command, message);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<DueIntentState?> LockAsync(
        DbConnection connection,
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            SELECT state FROM {_table}
            WHERE scope_key = @scope AND schedule_id = @schedule AND occurrence_id = @occurrence
            FOR UPDATE
            """
        );
        KeyParameters(command, key);
        return await command.ExecuteScalarAsync(cancellationToken) is int state
            ? (DueIntentState)state
            : null;
    }

    /// <inheritdoc />
    protected override async Task CancelAsync(
        DbConnection connection,
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {_table} SET state = 2, closed_at = clock_timestamp()
            WHERE scope_key = @scope AND schedule_id = @schedule AND occurrence_id = @occurrence
            """
        );
        KeyParameters(command, key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<int> CancelPendingAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        int maximum,
        CancellationToken cancellationToken
    )
    {
        // FOR UPDATE waits for a release that holds a row, then drops the row if it is no longer
        // pending; LIMIT counts only the rows that stay.
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            WITH selected AS (
                SELECT occurrence_id FROM {_table}
                WHERE scope_key = @scope AND schedule_id = @schedule AND state = 1
                ORDER BY due_at, occurrence_id
                LIMIT @maximum FOR UPDATE
            )
            UPDATE {_table} AS intent SET state = 2, closed_at = clock_timestamp()
            FROM selected
            WHERE intent.scope_key = @scope AND intent.schedule_id = @schedule
              AND intent.occurrence_id = selected.occurrence_id
            """
        );
        PostgresSql.Parameter(command, "scope", scopeKey);
        PostgresSql.Parameter(command, "schedule", scheduleId);
        PostgresSql.Parameter(command, "maximum", maximum);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<bool> HasPendingAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            SELECT EXISTS (
                SELECT 1 FROM {_table}
                WHERE scope_key = @scope AND schedule_id = @schedule AND state = 1
            )
            """
        );
        PostgresSql.Parameter(command, "scope", scopeKey);
        PostgresSql.Parameter(command, "schedule", scheduleId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<Guid>> ReleaseBatchAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset cutoff,
        int maximum,
        CancellationToken cancellationToken
    )
    {
        // One statement selects, marks and copies, so the outbox gets exactly the rows it marked.
        // The insert is ordered because the outbox's clock defaults, which order dispatch, are read
        // row by row.
        await using var command = PostgresSql.Command(
            connection,
            transaction,
            $"""
            WITH selected AS (
                SELECT schedule_id, occurrence_id FROM {_table}
                WHERE scope_key = @scope AND state = 1 AND due_at <= @cutoff
                ORDER BY due_at, schedule_id, occurrence_id
                LIMIT @maximum FOR UPDATE SKIP LOCKED
            ), released AS (
                UPDATE {_table} AS intent SET state = 3, closed_at = clock_timestamp()
                FROM selected
                WHERE intent.scope_key = @scope AND intent.schedule_id = selected.schedule_id
                  AND intent.occurrence_id = selected.occurrence_id
                RETURNING intent.*
            ), enqueued AS (
                INSERT INTO {_outbox}
                  (message_id, route_key, message_name, schema_version, payload, tenant_key,
                   correlation_id, causation_id, trace_parent, trace_state, attempts)
                SELECT message_id, route_key, message_name, schema_version, payload, tenant_key,
                       correlation_id, causation_id, trace_parent, trace_state, 0
                FROM released
                ORDER BY due_at, schedule_id, occurrence_id
            )
            SELECT message_id FROM released
            ORDER BY due_at, schedule_id, occurrence_id
            """
        );
        PostgresSql.Parameter(command, "scope", scopeKey);
        PostgresSql.Parameter(command, "cutoff", cutoff);
        PostgresSql.Parameter(command, "maximum", maximum);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        List<Guid> released = [];
        while (await reader.ReadAsync(cancellationToken))
            released.Add(reader.GetGuid(0));

        return released;
    }

    private static void KeyParameters(DbCommand command, DueIntentKey key)
    {
        PostgresSql.Parameter(command, "scope", key.ScopeKey);
        PostgresSql.Parameter(command, "schedule", key.ScheduleId);
        PostgresSql.Parameter(command, "occurrence", key.OccurrenceId);
    }
}
