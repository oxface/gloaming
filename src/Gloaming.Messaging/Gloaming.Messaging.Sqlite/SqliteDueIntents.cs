using System.Data.Common;
using Gloaming.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite due intents in one table, released into one outbox table, on the caller's
/// transaction.</summary>
/// <remarks>
/// <see cref="DueIntents{TStore}"/> holds the checks and decisions; this class issues the SQLite
/// statements. Every operation takes the database write lock with its first statement, so a
/// competing call waits up to the connection's default timeout and then fails with SQLITE_BUSY; a
/// release skips nothing. The object holds only the table identities and opens no connection, so it
/// can be constructed directly or registered with
/// <see cref="SqliteDueIntentServiceCollectionExtensions.AddSqliteDueIntents{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class SqliteDueIntents<TStore> : DueIntents<TStore>
{
    private const string Occurrence =
        "scope_key = @scope AND schedule_id = @schedule AND occurrence_id = @occurrence";

    private const string PendingOfSchedule =
        "scope_key = @scope AND schedule_id = @schedule AND state = 1";

    private readonly string _table;
    private readonly string _outbox;

    /// <summary>Binds the operations to their tables without opening a connection.</summary>
    /// <param name="table">The due-intent table, created from
    /// <see cref="SqliteMessagingSchema.CreateDueIntentTableSql"/>.</param>
    /// <param name="outbox">The module's outbox table in the same database, created from
    /// <see cref="SqliteMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a staged payload can
    /// have.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    public SqliteDueIntents(
        StorageTable table,
        StorageTable outbox,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    )
        : base(maxPayloadBytes)
    {
        _table = SqliteSql.Quote(table);
        _outbox = SqliteSql.Quote(outbox);
    }

    /// <inheritdoc />
    protected override void RequireLocking(DbTransaction transaction) =>
        SqliteSql.RequireTransaction(transaction, "Due-intent suppression or release");

    /// <inheritdoc />
    protected override async Task InsertAsync(
        DbTransaction transaction,
        DueIntentKey key,
        DateTimeOffset dueAt,
        OutgoingMessage message,
        CancellationToken cancellationToken
    )
    {
        SqliteSql.RequireTransaction(transaction, "Due-intent staging");

        await using var command = SqliteSql.Command(
            transaction,
            $"""
            INSERT INTO {_table}
              (scope_key, schedule_id, occurrence_id, due_at, state, message_id, route_key,
               message_name, schema_version, payload, tenant_key, correlation_id, causation_id,
               trace_parent, trace_state)
            VALUES (@scope, @schedule, @occurrence, @dueAt, 1, @id, @route,
                    @name, @schema, json(@payload), @tenant, @correlation, @causation,
                    @traceParent, @traceState)
            """
        );
        KeyParameters(command, key);
        SqliteSql.Parameter(command, "dueAt", SqliteSql.Microseconds(dueAt));
        SqliteSql.EnvelopeParameters(command, message);
        await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<DueIntentState?> LockAsync(
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    )
    {
        await SqliteSql.TakeWriteLockAsync(transaction, _table, "state", cancellationToken);
        await using var command = SqliteSql.Command(
            transaction,
            $"SELECT state FROM {_table} WHERE {Occurrence}"
        );
        KeyParameters(command, key);
        return
            await DatabaseCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken)
                is long state
            ? (DueIntentState)state
            : null;
    }

    /// <inheritdoc />
    protected override async Task MarkSuppressedAsync(
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"UPDATE {_table} SET state = 2, closed_at = {SqliteSql.Now} WHERE {Occurrence}"
        );
        KeyParameters(command, key);
        await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<int> SuppressBatchAsync(
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        int maxCount,
        CancellationToken cancellationToken
    )
    {
        // An UPDATE takes the write lock before it selects, so it sees what the last writer
        // committed.
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {_table} SET state = 2, closed_at = {SqliteSql.Now}
            WHERE rowid IN (
                SELECT rowid FROM {_table} WHERE {PendingOfSchedule}
                ORDER BY due_at, occurrence_id LIMIT @maxCount
            )
            """
        );
        SqliteSql.Parameter(command, "scope", scopeKey);
        SqliteSql.Parameter(command, "schedule", scheduleId);
        SqliteSql.Parameter(command, "maxCount", maxCount);
        return await DatabaseCancellation.RunAsync(command.ExecuteNonQueryAsync, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<bool> HasPendingAsync(
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"SELECT EXISTS (SELECT 1 FROM {_table} WHERE {PendingOfSchedule})"
        );
        SqliteSql.Parameter(command, "scope", scopeKey);
        SqliteSql.Parameter(command, "schedule", scheduleId);
        return await DatabaseCancellation.RunAsync(command.ExecuteScalarAsync, cancellationToken)
            is 1L;
    }

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<Guid>> ReleaseBatchAsync(
        DbTransaction transaction,
        string scopeKey,
        DateTimeOffset cutoff,
        int maxCount,
        CancellationToken cancellationToken
    )
    {
        // Both statements select the same rows: the insert takes the write lock before it selects,
        // and nothing else writes until the transaction ends.
        string selected = $"""
            FROM {_table}
            WHERE scope_key = @scope AND state = 1 AND due_at <= @cutoff
            ORDER BY due_at, schedule_id, occurrence_id LIMIT @maxCount
            """;

        // The rows are inserted in due order, and dispatch claims rows of one millisecond by rowid.
        // RETURNING has no defined order, so the rowid also orders the result.
        List<(Guid MessageId, long Row)> released = [];
        await using (
            var insert = SqliteSql.Command(
                transaction,
                $"""
                INSERT INTO {_outbox}
                  (message_id, route_key, message_name, schema_version, payload, tenant_key,
                   correlation_id, causation_id, trace_parent, trace_state, attempts)
                SELECT message_id, route_key, message_name, schema_version, payload, tenant_key,
                       correlation_id, causation_id, trace_parent, trace_state, 0
                {selected}
                RETURNING message_id, rowid
                """
            )
        )
        {
            BatchParameters(insert);
            await using var reader = await DatabaseCancellation.RunAsync(
                insert.ExecuteReaderAsync,
                cancellationToken
            );
            // The envelopes are copied and the lock is held, so nothing below can wait. A token
            // cancelled by now must not leave them beside occurrences that are still pending.
            // The insert returns the message ids it copied from this table.
            while (await reader.ReadAsync(CancellationToken.None))
                released.Add((SqliteSql.Id(reader, 0, _table), reader.GetInt64(1)));
        }

        await using var update = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {_table} SET state = 3, closed_at = {SqliteSql.Now}
            WHERE rowid IN (SELECT rowid {selected})
            """
        );
        BatchParameters(update);
        await update.ExecuteNonQueryAsync(CancellationToken.None);
        return [.. released.OrderBy(row => row.Row).Select(row => row.MessageId)];

        void BatchParameters(DbCommand command)
        {
            SqliteSql.Parameter(command, "scope", scopeKey);
            SqliteSql.Parameter(command, "cutoff", SqliteSql.Microseconds(cutoff));
            SqliteSql.Parameter(command, "maxCount", maxCount);
        }
    }

    private static void KeyParameters(DbCommand command, DueIntentKey key)
    {
        SqliteSql.Parameter(command, "scope", key.ScopeKey);
        SqliteSql.Parameter(command, "schedule", key.ScheduleId);
        SqliteSql.Parameter(command, "occurrence", key.OccurrenceId);
    }
}
