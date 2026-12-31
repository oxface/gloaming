using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Messaging.StorageAuthoring;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.SqlServer;

/// <summary>Processes the deliveries of one SQL Server inbox table, in the caller's
/// transaction.</summary>
/// <remarks>
/// <see cref="InboxProcessor{TStore}"/> holds the step; this class issues its SQL Server
/// statements. The caller begins a ReadCommitted transaction, passes it with the subscription's
/// handler and commits when a result returns. A handler error that SQL Server ends the whole
/// transaction for (a deadlock, or most errors under <c>XACT_ABORT ON</c>) leaves no savepoint to
/// roll back to, so it is never charged and the step throws
/// <see cref="InboxFailureAccountingException"/>. The step throws it too after a handler that began
/// a transaction as SQL text and left it open, because the caller's commit would then store
/// nothing. The object holds the table identity, retry delay
/// and failure policy and opens no connection, so it can be constructed directly or registered with
/// <see cref="SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxProcessor{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqlServerInboxProcessor<TStore> : InboxProcessor<TStore>
{
    private readonly string _table;

    // @@TRANCOUNT when a step locked its deliveries, by the instance of each. Not by transaction: a
    // handler can run another step on the same one, which starts with a count of its own.
    private readonly ConditionalWeakTable<RetainedIncoming, StrongBox<int>> _transactionCounts = [];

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
    /// <exception cref="ArgumentException">A table name is longer than 128 UTF-16 code
    /// units.</exception>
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
        DriverTransaction.RequireReadCommitted(transaction, "Inbox processing");

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<RetainedIncoming>> LockAsync(
        DbTransaction transaction,
        string subscriptionKey,
        int batchSize,
        CancellationToken cancellationToken
    )
    {
        // In place of FOR UPDATE SKIP LOCKED: "pending" lists the eligible deliveries without
        // keeping locks, and "claimed" locks each, or skips a locked one, and checks it again,
        // until the outer TOP has its number. The step holds its locks while the handler runs
        // (README, "Locking"), so: the inner TOP keeps a sort and the first check below the lock;
        // ix_pending is named because through the primary key a backlog of thousands locks the
        // whole table; the lock is taken through the clustered index, the literal 1 in
        // FORCESEEK(1(...)) because that index always has ID 1, so that intake, which locks key
        // ranges of the primary key, does not wait for the handler; the seek gives both clustered
        // keys, because deliveries can share a received_at; and MAXDOP 1 stops a parallel plan from
        // locking a delivery per thread.
        //
        // Other operations lock the primary key entry before the row, so from here on the step
        // never asks for the entry: completion and failure accounting write through the clustered
        // key read here.
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            {ReadTransactionCount}
            {SqlServerSql.DeclareNow}
            SELECT TOP ({batchSize}) claimed.*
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
        var count = TransactionCountParameter(command);
        var locked = await DriverRows.ReadAsync(
            command,
            SqlServerInboxRows.Retained,
            cancellationToken
        );
        // An output parameter has its value once the reader is closed.
        var before = new StrongBox<int>((int)count.Value!);
        foreach (var delivery in locked)
            _transactionCounts.Add(delivery, before);

        return locked;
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
            {ReadTransactionCount}
            {SqlServerSql.DeclareNow}
            UPDATE {_table} SET processed_at = {SqlServerSql.Now}, revision = revision + 1
            WHERE {LockedRow}
            """
        );
        return await WriteOutcomeAsync(command, delivery);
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
            {ReadTransactionCount}
            {SqlServerSql.DeclareNow}
            UPDATE {_table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqlServerSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter = 1 THEN {SqlServerSql.Now} ELSE NULL END,
                available_at = {available}
            WHERE {LockedRow}
            """;
        return await WriteOutcomeAsync(command, delivery);
    }

    // The row the step holds, by the clustered key it was locked through and nothing else: a predicate
    // on the identity would lock the primary key entry.
    private const string LockedRow =
        "received_at = @received AND receipt_id = @receipt AND processed_at IS NULL AND dead_lettered_at IS NULL";

    // Heads a command's text, so that nothing the command itself runs, such as a trigger, counts.
    private const string ReadTransactionCount = "SET @transactionCount = @@TRANCOUNT;";

    private static DbParameter TransactionCountParameter(DbCommand command)
    {
        var count = command.CreateParameter();
        count.ParameterName = "transactionCount";
        count.DbType = DbType.Int32;
        count.Direction = ParameterDirection.Output;
        command.Parameters.Add(count);
        return count;
    }

    // Writes the completion or the failure of the delivery. A BEGIN TRANSACTION that the handler sent
    // as SQL text and left open only raises the count, and the caller's commit then lowers it and
    // stores nothing. The rollback to the savepoint doesn't lower it either, so neither outcome can be
    // stored, and reporting one would hide that.
    private async Task<bool> WriteOutcomeAsync(DbCommand command, RetainedIncoming delivery)
    {
        SqlServerSql.Parameter(command, "received", delivery.ReceivedAt);
        SqlServerSql.Parameter(command, "receipt", delivery.ReceiptId);
        var count = TransactionCountParameter(command);
        int changed = await SqlServerSql.ExecuteCountAsync(command, CancellationToken.None);
        if (
            _transactionCounts.TryGetValue(delivery, out var before)
            && (int)count.Value! > before.Value
        )
            throw new InvalidOperationException(
                "An inbox handler began a transaction as SQL text and left it open, so the caller's commit would store nothing."
            );

        return changed == 1;
    }
}
