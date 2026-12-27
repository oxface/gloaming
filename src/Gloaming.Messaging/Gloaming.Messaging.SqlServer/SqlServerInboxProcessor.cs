using System.Data.Common;
using Gloaming.Messaging.StorageAuthoring;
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
    /// <see cref="InboxFailure.SubscriptionKey"/>; a delivery whose envelope cannot be
    /// rebuilt bypasses it.</param>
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
        // In place of FOR UPDATE SKIP LOCKED: "pending" lists the eligible deliveries without
        // keeping locks, and "claimed" locks one, or skips a locked one, and checks it again. The
        // step holds its locks while the handler runs (README, "Locking"), so: the inner TOP keeps
        // a sort and the first check below the lock; ix_pending is named because through the
        // primary key a backlog of thousands locks the whole table; the lock is taken through the
        // clustered index, the literal 1 in FORCESEEK(1(...)) because that index always has ID 1,
        // so that intake, which locks key ranges of the primary key, does not wait for the handler;
        // the seek gives both clustered keys, because deliveries can share a received_at; and
        // MAXDOP 1 stops a parallel plan from locking a delivery per thread.
        //
        // Other operations lock the primary key entry before the row, so from here on the step
        // never asks for the entry: completion and failure accounting write through the clustered
        // key read here.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {SqlServerSql.DeclareNow}
            SELECT TOP (1) claimed.*
            FROM (
                SELECT TOP ({long.MaxValue}) producer_key, message_id, available_at, received_at, receipt_id
                FROM {_table} WITH (READCOMMITTEDLOCK, READPAST, ROWLOCK, FORCESEEK(ix_pending(subscription_key, available_at)))
                WHERE subscription_key = @subscription AND processed_at IS NULL AND dead_lettered_at IS NULL
                  AND available_at <= {SqlServerSql.Now}
                ORDER BY available_at, received_at, producer_key, message_id
            ) AS pending
            CROSS APPLY (
                SELECT {SqlServerInboxRows.RetainedColumns}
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
        await using var reader = await DriverCallCancellation.RunAsync(
            command.ExecuteReaderAsync,
            cancellationToken
        );
        return await DriverCallCancellation.RunAsync(reader.ReadAsync, cancellationToken)
            ? SqlServerInboxRows.Retained(reader)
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
            {SqlServerSql.DeclareNow}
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
            {SqlServerSql.DeclareNow}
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
