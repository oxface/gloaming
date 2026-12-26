using System.Data.Common;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.SqlServer;

/// <summary>One SQL Server inbox processing step from one inbox table, in the caller's transaction.</summary>
/// <remarks>
/// <see cref="InboxProcessor{TStore}"/> holds the step; this class issues its SQL Server
/// statements. The caller begins a ReadCommitted transaction, passes it with the subscription's
/// handler and commits when a result returns. A handler error that SQL Server ends the whole
/// transaction for (a deadlock, or any error under <c>XACT_ABORT ON</c>) leaves no savepoint to
/// roll back to, so it is never charged and the step throws
/// <see cref="InboxFailureAccountingException"/>. The object holds the table identity, retry delay
/// and failure policy and opens no connection, so it can be constructed directly or registered with
/// <see cref="SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxProcessor{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqlServerInboxProcessor<TStore> : InboxProcessor<TStore>
{
    private readonly string _table;

    /// <summary>Binds processing to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="SqlServerMessagingSchema.CreateInboxTableSql"/>.</param>
    /// <param name="retryDelay">Nonnegative delay before a failed delivery is eligible again when
    /// there is no failure policy; zero makes it eligible at once. Other eligible work may proceed
    /// while the delivery waits.</param>
    /// <param name="failurePolicy">The consumer's policy for every subscription's handler and
    /// completion failures, or null to retry after <paramref name="retryDelay"/>.
    /// It is called after successful rollback to the savepoint, with the subscription key in
    /// <see cref="InboxFailure.SubscriptionKey"/>; unreadable retained envelopes bypass it.</param>
    /// <param name="logger">Records each failure returned as a result, while its activity is
    /// current, or null. A thrown failure is left to the caller to log.</param>
    /// <exception cref="ArgumentException">A table name is longer than 128 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryDelay"/> is negative.</exception>
    public SqlServerInboxProcessor(
        StorageTable table,
        TimeSpan retryDelay,
        IInboxFailurePolicy<TStore>? failurePolicy = null,
        ILogger? logger = null
    )
        : base(retryDelay, failurePolicy, logger)
    {
        _table = SqlServerSql.Quote(table);
    }

    /// <inheritdoc />
    protected override void RequireLocking(DbTransaction transaction) =>
        SqlServerSql.RequireTransaction(transaction, "Inbox processing", readCommitted: true);

    /// <inheritdoc />
    protected override async Task<RetainedIncoming?> LockNextAsync(
        DbTransaction transaction,
        string subscriptionKey,
        CancellationToken cancellationToken
    )
    {
        // In place of FOR UPDATE SKIP LOCKED, in the shape of the outbox claim: "pending" lists the
        // eligible deliveries in order and keeps no lock on them, then "claimed" locks one, or skips
        // it when another step holds it, and checks it again in case it changed since it was read.
        // The inner TOP admits every row; it keeps a sort and the first check below the lock.
        //
        // The step holds its locks for as long as the handler runs, so the hints exclude the plans
        // that were seen to lock more. They don't exclude a sort, which another key order in the
        // pending index causes: if thousands of sorted candidates are processed before the step
        // reaches them, its locks can still end in a table lock. The pending index is named because the primary key starts with
        // the subscription too: read through that key, a backlog of thousands ended in a lock on the
        // whole table. The lock is taken through the clustered index, which always has ID 1, because
        // a lock on the primary key would make intake, which locks key ranges there, wait for the
        // handler. The seek needs both clustered keys, so that it visits one row: deliveries can
        // share a received_at, and passing thousands of them also ended in a table lock. MAXDOP 1 is
        // there because each thread of a parallel plan locks a delivery of its own.
        //
        // The lock order of the inbox is the primary key entry first, then the clustered row. The step
        // starts at the row, so from here on it must not ask for the entry: an operation that found the
        // delivery by its identity can hold that entry and wait for the row. Completion and failure
        // accounting therefore write through the clustered key read here.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            SELECT TOP (1) claimed.*
            FROM (
                SELECT TOP ({long.MaxValue}) producer_key, message_id, available_at, received_at, receipt_id
                FROM {_table} WITH (READCOMMITTEDLOCK, READPAST, ROWLOCK, FORCESEEK(ix_pending(subscription_key, available_at)))
                WHERE subscription_key = @subscription AND processed_at IS NULL AND dead_lettered_at IS NULL
                  AND available_at <= {SqlServerSql.Now}
                ORDER BY available_at, received_at, producer_key, message_id
            ) AS pending
            CROSS APPLY (
                SELECT {InboxRows.RetainedColumns}
                FROM {_table} WITH (UPDLOCK, READPAST, ROWLOCK, FORCESEEK(1(received_at, receipt_id)))
                WHERE received_at = pending.received_at AND receipt_id = pending.receipt_id
                  AND subscription_key = @subscription AND producer_key = pending.producer_key
                  AND message_id = pending.message_id
                  AND processed_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqlServerSql.Now}
            ) AS claimed
            ORDER BY pending.available_at, pending.received_at, pending.producer_key, pending.message_id
            OPTION (MAXDOP 1)
            """
        );
        SqlServerSql.Parameter(command, "subscription", subscriptionKey);
        await using var reader = await DatabaseCancellation.RunAsync(
            command.ExecuteReaderAsync,
            cancellationToken
        );
        return await DatabaseCancellation.RunAsync(reader.ReadAsync, cancellationToken)
            ? InboxRows.Retained(reader)
            : null;
    }

    /// <inheritdoc />
    protected override async Task<bool> CompleteAsync(
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery
    )
    {
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            UPDATE {_table} SET processed_at = {SqlServerSql.Now}, revision = revision + 1
            WHERE {LockedRow}
            """
        );
        LockedRowParameters(command, delivery);
        return await SqlServerSql.ExecuteCountAsync(command, CancellationToken.None) == 1;
    }

    /// <inheritdoc />
    protected override async Task<bool> RecordFailureAsync(
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery,
        AccountedFailure failure
    )
    {
        await using var command = SqlServerSql.Command(transaction, "");
        string available = SqlServerSql.FailureParameters(command, failure);
        command.CommandText = $"""
            UPDATE {_table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqlServerSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter = 1 THEN {SqlServerSql.Now} ELSE NULL END,
                available_at = {available}
            WHERE {LockedRow}
            """;
        LockedRowParameters(command, delivery);
        return await SqlServerSql.ExecuteCountAsync(command, CancellationToken.None) == 1;
    }

    // The row the step holds, by the clustered key it was locked through and nothing else: a predicate
    // on the identity would lock the primary key entry.
    private const string LockedRow =
        "received_at = @received AND receipt_id = @receipt AND processed_at IS NULL AND dead_lettered_at IS NULL";

    private static void LockedRowParameters(DbCommand command, RetainedIncoming delivery)
    {
        SqlServerSql.Parameter(command, "received", delivery.ReceivedAt);
        SqlServerSql.Parameter(command, "receipt", delivery.ReceiptId);
    }
}
