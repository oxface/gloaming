using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.SqlServer;

/// <summary>One-message SQL Server dispatch from one outbox table. No transaction is held across
/// transport publication.</summary>
/// <remarks>
/// <see cref="OutboxDispatcher{TStore}"/> holds the dispatch sequence; this class issues its SQL
/// Server statements, each step in a ReadCommitted transaction. Construct it directly or register
/// it with
/// <see cref="SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDispatcher{TStore, TPublisher}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public sealed class SqlServerOutboxDispatcher<TStore> : OutboxDispatcher<TStore>
{
    private readonly string[]? routeKeys;
    private readonly string table;

    /// <summary>Binds dispatch to one outbox table and publisher without opening a connection.</summary>
    /// <param name="table">The outbox table, created from
    /// <see cref="SqlServerMessagingSchema.CreateOutboxTableSql"/>.</param>
    /// <param name="publisher">The consumer's publisher, which interprets route keys and defines
    /// transport acceptance.</param>
    /// <param name="options">The lease, default retry delay and optional route selection. The route
    /// keys are copied here.</param>
    /// <param name="failurePolicy">The consumer's policy for publication failures, or null to retry
    /// after <see cref="OutboxDispatchOptions.RetryDelay"/> indefinitely.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <param name="timeProvider">Times the publication deadline; the system provider when null.</param>
    /// <exception cref="ArgumentException">A table name is longer than 128 characters, or the route
    /// selection is empty or holds a key that <see cref="MessagingStorageRules.AdmitKey"/> refuses.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The lease is not positive or the retry delay is
    /// negative.</exception>
    public SqlServerOutboxDispatcher(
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
        this.table = SqlServerSql.Quote(table);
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
        // In place of FOR UPDATE SKIP LOCKED. UPDLOCK holds every row it reads, not only the row
        // taken, when the plan tests a condition or sorts above the read, and the other workers
        // then find no work. So "pending" lists the eligible rows from the pending index in the
        // claim's order and keeps no lock on them. "claimed" then locks one row by its key, or skips
        // it when another transaction holds it, and checks it again: another claim may have
        // committed since the index was read, and without the check this one would take the same
        // message under a live lease. The inner TOP admits every row; it is there because SQL
        // Server moves no condition across a TOP, so none is left to test after the lock. Without
        // it, a selection of 200 routes was tested there. READCOMMITTEDLOCK lets READPAST skip
        // locked rows with READ_COMMITTED_SNAPSHOT on too, and FORCESEEK keeps a plan from scanning
        // the table. The statement clock is one instant, so eligibility and the new lease use the
        // same time.
        await using var command = SqlServerSql.Command(connection, transaction, "");
        SqlServerSql.Parameter(command, "token", leaseToken);
        string leaseUntil = SqlServerSql.Later(
            command,
            "lease",
            SqlServerSql.Now,
            Options.LeaseDuration
        );
        string routes = "";
        if (routeKeys is not null)
        {
            for (int index = 0; index < routeKeys.Length; index++)
                SqlServerSql.Parameter(command, "route" + index, routeKeys[index]);
            routes =
                "AND route_key IN ("
                + string.Join(", ", routeKeys.Select((_, index) => "@route" + index))
                + ")";
        }

        command.CommandText = $"""
            WITH candidate AS (
                SELECT TOP (1) claimed.*
                FROM (
                    SELECT TOP ({long.MaxValue}) message_id, available_at, queued_at
                    FROM {table} WITH (READCOMMITTEDLOCK, READPAST, ROWLOCK, FORCESEEK)
                    WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqlServerSql.Now}
                      AND (lease_until IS NULL OR lease_until <= {SqlServerSql.Now})
                      {routes}
                    ORDER BY available_at, queued_at, message_id
                ) AS pending
                JOIN {table} AS claimed WITH (UPDLOCK, READPAST, ROWLOCK, FORCESEEK)
                    ON claimed.message_id = pending.message_id
                WHERE claimed.dispatched_at IS NULL AND claimed.dead_lettered_at IS NULL
                  AND claimed.available_at <= {SqlServerSql.Now}
                  AND (claimed.lease_until IS NULL OR claimed.lease_until <= {SqlServerSql.Now})
                ORDER BY pending.available_at, pending.queued_at, pending.message_id
            )
            UPDATE candidate
            SET lease_token = @token, lease_until = {leaseUntil},
                attempts = attempts + 1, revision = revision + 1
            OUTPUT inserted.message_id, inserted.route_key, inserted.message_name, inserted.schema_version,
                   inserted.payload, inserted.tenant_key, inserted.correlation_id, inserted.causation_id,
                   inserted.trace_parent, inserted.trace_state;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetString(4),
            SqlServerSql.Text(reader, 5),
            SqlServerSql.Text(reader, 6),
            SqlServerSql.Text(reader, 7),
            SqlServerSql.Text(reader, 8),
            SqlServerSql.Text(reader, 9)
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
        // on an undispatched, non-dead-lettered row (the recovery-state check). An UPDATE reads its
        // target rows under update locks even with READ_COMMITTED_SNAPSHOT on, so waiting on a
        // successor's uncommitted claim evaluates the predicate on the row it commits.
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {table}
            SET dispatched_at = {SqlServerSql.Now}, lease_token = NULL, lease_until = NULL,
                revision = revision + 1
            WHERE message_id = @id AND lease_token = @token
            """
        );
        SqlServerSql.Parameter(command, "id", messageId);
        SqlServerSql.Parameter(command, "token", leaseToken);
        return await SqlServerSql.ExecuteCountAsync(command, CancellationToken.None) == 1;
    }

    /// <inheritdoc />
    protected override async Task<FailureCounts?> LockFailureCountsAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid messageId,
        Guid leaseToken
    )
    {
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            SELECT failure_count, failures_since_redrive FROM {table} WITH (UPDLOCK, ROWLOCK)
            WHERE message_id = @id AND lease_token = @token
            """
        );
        SqlServerSql.Parameter(command, "id", messageId);
        SqlServerSql.Parameter(command, "token", leaseToken);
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
        await using var command = SqlServerSql.Command(connection, transaction, "");
        string available = SqlServerSql.FailureParameters(command, failure);
        command.CommandText = $"""
            UPDATE {table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqlServerSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter = 1 THEN {SqlServerSql.Now} ELSE NULL END,
                available_at = {available},
                lease_token = NULL, lease_until = NULL
            WHERE message_id = @id AND lease_token = @token
            """;
        SqlServerSql.Parameter(command, "id", messageId);
        SqlServerSql.Parameter(command, "token", leaseToken);
        return await SqlServerSql.ExecuteCountAsync(command, CancellationToken.None) == 1;
    }
}
