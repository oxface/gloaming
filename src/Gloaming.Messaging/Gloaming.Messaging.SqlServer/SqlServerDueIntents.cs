using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server due intents in one table, released into one outbox table, on the caller's
/// transaction.</summary>
/// <remarks>
/// <see cref="DueIntents{TStore}"/> holds the checks and decisions; this class issues the SQL Server
/// statements. Staging accepts any isolation; suppression and release require ReadCommitted.
/// Suppression waits for a holder and decides on what it committed. Release skips occurrences that
/// another transaction holds. Batch suppression locks every pending occurrence of the schedule, not
/// only those that it suppresses, until the caller's transaction ends. The object holds only the table
/// identities and opens no connection, so it can be constructed directly or registered with
/// <see cref="SqlServerDueIntentServiceCollectionExtensions.AddSqlServerDueIntents{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's registration.</typeparam>
public sealed class SqlServerDueIntents<TStore> : DueIntents<TStore>
{
    // The clustered index always has ID 1, so its name is the consumer's.
    private const string ByKey = "FORCESEEK(1(scope_key, schedule_id, occurrence_id))";
    private const string ByPendingEntry =
        "FORCESEEK(ix_pending(scope_key, due_at, schedule_id, occurrence_id))";
    private const string BySchedule = "FORCESEEK(1(scope_key, schedule_id))";

    // A caller's savepoint of the same name would no longer be the one that its name finds.
    private const string ReleaseSavepoint = "gloaming_due_intent_release";

    private readonly string _table;
    private readonly string _outbox;

    /// <summary>Binds the operations to their tables without opening a connection.</summary>
    /// <param name="table">The due-intent table, created from
    /// <see cref="SqlServerMessagingSchema.CreateDueIntentTableSql"/>.</param>
    /// <param name="outbox">The module's outbox table in the same database, created from
    /// <see cref="SqlServerMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a staged payload can
    /// have.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 UTF-16 code units.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    public SqlServerDueIntents(
        StorageTable table,
        StorageTable outbox,
        int maxPayloadBytes = JsonAdmission.DefaultMaxBytes
    )
        : base(maxPayloadBytes)
    {
        _table = SqlServerSql.Quote(table);
        _outbox = SqlServerSql.Quote(outbox);
    }

    /// <inheritdoc />
    protected override void RequireLocking(DbTransaction transaction) =>
        DriverTransaction.RequireReadCommitted(transaction, "Due-intent suppression or release");

    /// <inheritdoc />
    protected override async Task InsertAsync(
        DbTransaction transaction,
        DueIntentKey key,
        DateTimeOffset dueAt,
        OutgoingMessage message,
        CancellationToken cancellationToken
    )
    {
        DriverTransaction.RequireOpen(transaction, "Due-intent staging");

        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            INSERT INTO {_table}
              (scope_key, schedule_id, occurrence_id, due_at, state, message_id, route_key,
               message_name, schema_version, payload, tenant_key, correlation_id, causation_id,
               trace_parent, trace_state)
            VALUES (@scope, @schedule, @occurrence, @dueAt, 1, @id, @route,
                    @name, @schema, @payload, @tenant, @correlation, @causation,
                    @traceParent, @traceState)
            """
        );
        KeyParameters(command, key);
        SqlServerSql.Parameter(command, "dueAt", dueAt);
        SqlServerSql.Parameter(command, "id", message.MessageId);
        SqlServerSql.Parameter(command, "route", message.RouteKey);
        SqlServerSql.Parameter(command, "name", message.MessageName);
        SqlServerSql.Parameter(command, "schema", message.SchemaVersion);
        SqlServerSql.Parameter(command, "payload", SqlServerSql.Payload(message.Payload));
        SqlServerSql.Parameter(command, "tenant", message.TenantKey);
        SqlServerSql.Parameter(command, "correlation", message.CorrelationId);
        SqlServerSql.Parameter(command, "causation", message.CausationId);
        SqlServerSql.Parameter(command, "traceParent", message.TraceParent);
        SqlServerSql.Parameter(command, "traceState", message.TraceState);
        await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<DueIntentState?> LockAsync(
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    )
    {
        // UPDLOCK waits for a holder, also under READ_COMMITTED_SNAPSHOT, and then reads the row it
        // committed.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            SELECT state FROM {_table} WITH (UPDLOCK, ROWLOCK, {ByKey})
            WHERE scope_key = @scope AND schedule_id = @schedule AND occurrence_id = @occurrence
            """
        );
        KeyParameters(command, key);
        var states = await DriverRows.ReadAsync(
            command,
            reader => (DueIntentState)reader.GetInt32(0),
            cancellationToken
        );
        return states.Count > 0 ? states[0] : null;
    }

    /// <inheritdoc />
    protected override async Task MarkSuppressedAsync(
        DbTransaction transaction,
        DueIntentKey key,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            UPDATE {_table} SET state = 2, closed_at = {SqlServerSql.Now}
            WHERE scope_key = @scope AND schedule_id = @schedule AND occurrence_id = @occurrence
            """
        );
        KeyParameters(command, key);
        await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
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
        // UPDLOCK waits for a release that holds a row, then passes the row if it is no longer
        // pending, so TOP counts only the rows that stay.
        //
        // The read goes through the clustered index, which every operation locks before the entries
        // of the other indexes. Through ix_pending it would hold the entry of a row while it waits for
        // that row, and the release that holds the row needs the entry next: a deadlock. The price is
        // that the clustered index isn't in due order, so the read locks all pending rows of the
        // schedule before it sorts them. MAXDOP 1 has two suppressions of one schedule lock in the
        // same order.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            WITH selected AS (
                SELECT TOP (@maxCount) state, closed_at
                FROM {_table} WITH (UPDLOCK, ROWLOCK, {BySchedule})
                WHERE scope_key = @scope AND schedule_id = @schedule AND state = 1
                ORDER BY due_at, occurrence_id
            )
            UPDATE selected SET state = 2, closed_at = {SqlServerSql.Now}
            OPTION (MAXDOP 1)
            """
        );
        SqlServerSql.Parameter(command, "scope", scopeKey);
        SqlServerSql.Parameter(command, "schedule", scheduleId);
        SqlServerSql.Parameter(command, "maxCount", maxCount);
        return await SqlServerSql.ExecuteCountAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<bool> HasPendingAsync(
        DbTransaction transaction,
        string scopeKey,
        Guid scheduleId,
        CancellationToken cancellationToken
    )
    {
        // Without READ_COMMITTED_SNAPSHOT a read waits for the rows that others hold. This one seeks
        // the schedule, so it doesn't meet the rows of another one, as ix_pending has them.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            SELECT TOP (1) state FROM {_table} WITH ({BySchedule})
            WHERE scope_key = @scope AND schedule_id = @schedule AND state = 1
            """
        );
        SqlServerSql.Parameter(command, "scope", scopeKey);
        SqlServerSql.Parameter(command, "schedule", scheduleId);
        var pending = await DriverRows.ReadAsync(
            command,
            reader => reader.GetInt32(0),
            cancellationToken
        );
        return pending.Count > 0;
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
        // One command of four statements, because OUTPUT INTO refuses a table with check constraints,
        // which the outbox has.
        //
        // The first locks the batch, in the two steps of SqlServerOutboxDispatcher.Candidates: "due"
        // lists the due rows in release order without keeping locks, and "claimed" locks each by its
        // key, or skips a locked one, and checks it again. The inner TOP keeps a sort below the locking
        // read, which would otherwise lock the whole backlog. ix_pending is named because the primary
        // key starts with the scope too and holds the closed rows.
        //
        // The subquery then locks the row's entry in ix_pending, which the third statement removes, or
        // passes the row if the entry is held. Otherwise a reader that holds the entry and waits for the
        // row would deadlock with that statement. It compares with "claimed", because with "due" it also
        // locks the entries of rows that the claim skipped. Its TOP is there, as in retention, so that SQL
        // Server can't make it a join in another order. XLOCK also passes what a reader holds with a
        // shared lock: an update lock would be granted beside it, and the third statement would wait.
        //
        // The second copies the messages. The outbox's defaults would give all of them one time, and
        // dispatch would follow the message IDs, so queued_at rises by 100 ns, the smallest step of its
        // type, for each row in release order. Without ROWLOCK, SQL Server locks whole pages for some
        // hundred rows in a nearly empty outbox, and every enqueue then waits for this transaction.
        //
        // An error such as a duplicate message ID ends its statement and not the command, and a caller can
        // commit after it. So the copy and the update are undone together, by a savepoint: with the update
        // alone the messages would be lost, and with the copy alone they would be published and released
        // again. The error still reaches the reader. A cancellation or a command timeout ends the command,
        // so after those only the caller's rollback undoes the copy.
        // Beside another open result set of the transaction SQL Server sets no savepoint: it ends the
        // command and the transaction (error 3981).
        //
        // Both later statements find the rows by their keys. A scan would wait for the rows that a
        // suppression holds while that suppression waits for this batch.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            DECLARE @batch TABLE (
                due_at datetimeoffset(7) NOT NULL, schedule_id uniqueidentifier NOT NULL,
                occurrence_id uniqueidentifier NOT NULL, message_id uniqueidentifier NOT NULL,
                PRIMARY KEY (due_at, schedule_id, occurrence_id)
            );
            INSERT INTO @batch (due_at, schedule_id, occurrence_id, message_id)
            SELECT TOP (@maxCount) due.due_at, due.schedule_id, due.occurrence_id, claimed.message_id
            FROM (
                SELECT TOP ({long.MaxValue}) due_at, schedule_id, occurrence_id
                FROM {_table} WITH (READCOMMITTEDLOCK, READPAST, ROWLOCK, FORCESEEK(ix_pending(scope_key, due_at)))
                WHERE scope_key = @scope AND state = 1 AND due_at <= @cutoff
                ORDER BY due_at, schedule_id, occurrence_id
            ) AS due
            JOIN {_table} AS claimed WITH (XLOCK, READPAST, ROWLOCK, {ByKey})
                ON claimed.scope_key = @scope AND claimed.schedule_id = due.schedule_id
                AND claimed.occurrence_id = due.occurrence_id
            WHERE claimed.state = 1
                AND EXISTS (
                    SELECT TOP (@maxCount) 1 FROM {_table} AS entry WITH (XLOCK, READPAST, ROWLOCK, {ByPendingEntry})
                    WHERE entry.scope_key = @scope AND entry.due_at = claimed.due_at
                        AND entry.schedule_id = claimed.schedule_id
                        AND entry.occurrence_id = claimed.occurrence_id AND entry.state = 1
                )
            ORDER BY due.due_at, due.schedule_id, due.occurrence_id
            OPTION (MAXDOP 1);
            IF @@ERROR <> 0 RETURN;
            SAVE TRANSACTION {ReleaseSavepoint};
            INSERT INTO {_outbox} WITH (ROWLOCK)
              (message_id, route_key, message_name, schema_version, payload, tenant_key,
               correlation_id, causation_id, trace_parent, trace_state, attempts, available_at,
               queued_at)
            SELECT intent.message_id, intent.route_key, intent.message_name, intent.schema_version,
                   intent.payload, intent.tenant_key, intent.correlation_id, intent.causation_id,
                   intent.trace_parent, intent.trace_state, 0, {SqlServerSql.Now},
                   DATEADD(nanosecond,
                       100 * ROW_NUMBER() OVER (ORDER BY batch.due_at, batch.schedule_id, batch.occurrence_id),
                       {SqlServerSql.Now})
            FROM @batch AS batch
            JOIN {_table} AS intent WITH (ROWLOCK, {ByKey})
                ON intent.scope_key = @scope AND intent.schedule_id = batch.schedule_id
                AND intent.occurrence_id = batch.occurrence_id;
            IF @@ERROR <> 0 BEGIN ROLLBACK TRANSACTION {ReleaseSavepoint}; RETURN; END;
            UPDATE intent SET state = 3, closed_at = {SqlServerSql.Now}
            FROM @batch AS batch
            JOIN {_table} AS intent WITH (ROWLOCK, {ByKey})
                ON intent.scope_key = @scope AND intent.schedule_id = batch.schedule_id
                AND intent.occurrence_id = batch.occurrence_id;
            IF @@ERROR <> 0 BEGIN ROLLBACK TRANSACTION {ReleaseSavepoint}; RETURN; END;
            SELECT message_id AS {OwnResultSet.Marker} FROM @batch
            ORDER BY due_at, schedule_id, occurrence_id;
            """
        );
        SqlServerSql.Parameter(command, "scope", scopeKey);
        SqlServerSql.Parameter(command, "cutoff", cutoff);
        SqlServerSql.Parameter(command, "maxCount", maxCount);

        var rows = await OwnResultSet.ReadAsync(command, cancellationToken);
        return [.. rows.Select(row => (Guid)row[0])];
    }

    private static void KeyParameters(DbCommand command, DueIntentKey key)
    {
        SqlServerSql.Parameter(command, "scope", key.ScopeKey);
        SqlServerSql.Parameter(command, "schedule", key.ScheduleId);
        SqlServerSql.Parameter(command, "occurrence", key.OccurrenceId);
    }
}
