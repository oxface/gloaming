using System.Data.Common;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.SqlServer;

/// <summary>One SQL Server inbox processing step from one inbox table, in the caller's transaction.</summary>
/// <remarks>
/// <see cref="InboxProcessor{TStore}"/> holds the step; this class issues its SQL Server
/// statements. The caller begins a ReadCommitted transaction, passes it with the subscription's
/// handler and commits when a result returns; a subscription key longer than 200 characters is
/// refused with <see cref="ArgumentException"/>. A handler error that SQL Server ends the whole
/// transaction for (a deadlock, or any error under <c>XACT_ABORT ON</c>) leaves no savepoint to
/// roll back to, so it is never charged and the step throws
/// <see cref="InboxFailureAccountingException"/>. The object holds the table identity, options and
/// failure policy and opens no connection, so it can be constructed directly or registered with
/// <see cref="SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxProcessor{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqlServerInboxProcessor<TStore> : InboxProcessor<TStore>
{
    private readonly string table;

    /// <summary>Binds processing to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="SqlServerMessagingSchema.CreateInboxTableSql"/>.</param>
    /// <param name="options">The default retry delay when there is no failure policy.</param>
    /// <param name="failurePolicy">The consumer's policy for every subscription's handler and
    /// completion failures, or null to retry after <see cref="InboxProcessingOptions.RetryDelay"/>.
    /// It is called after successful rollback to the savepoint, with the subscription key in
    /// <see cref="InboxFailure.SubscriptionKey"/>; unreadable retained envelopes bypass it.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <exception cref="ArgumentException">A table name is longer than 128 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The default retry delay is negative.</exception>
    public SqlServerInboxProcessor(
        StorageTable table,
        InboxProcessingOptions options,
        IInboxFailurePolicy<TStore>? failurePolicy = null,
        ILogger? logger = null
    )
        : base(options, failurePolicy, logger)
    {
        this.table = SqlServerSql.Quote(table);
    }

    /// <inheritdoc />
    protected override void RequireStep(DbTransaction transaction, string subscriptionKey)
    {
        SqlServerSql.RequireKey(subscriptionKey);
        SqlServerSql.RequireTransaction(transaction, "Inbox processing", readCommitted: true);
    }

    /// <inheritdoc />
    protected override async Task<RetainedIncoming?> LockNextAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        CancellationToken cancellationToken
    )
    {
        // UPDLOCK holds the delivery until the caller's transaction ends and READPAST skips the
        // deliveries other steps hold. The pending index has the ORDER BY's key order after the
        // subscription, so the scan stops at the first row it can lock.
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            SELECT TOP (1) producer_key, message_id, failure_count, failures_since_redrive,
                message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state
            FROM {table} WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE subscription_key = @subscription AND processed_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqlServerSql.Now}
            ORDER BY available_at, received_at, producer_key, message_id
            """
        );
        SqlServerSql.Parameter(command, "subscription", subscriptionKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new(
            reader.GetString(0),
            reader.GetGuid(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetString(6),
            SqlServerSql.Text(reader, 7),
            SqlServerSql.Text(reader, 8),
            SqlServerSql.Text(reader, 9),
            SqlServerSql.Text(reader, 10),
            SqlServerSql.Text(reader, 11)
        );
    }

    /// <inheritdoc />
    protected override async Task<bool> CompleteAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery
    )
    {
        await using var command = SqlServerSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {table} SET processed_at = {SqlServerSql.Now}, revision = revision + 1
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        InboxRows.IdentityParameters(
            command,
            subscriptionKey,
            delivery.ProducerKey,
            delivery.MessageId
        );
        return await SqlServerSql.ExecuteCountAsync(command, CancellationToken.None) == 1;
    }

    /// <inheritdoc />
    protected override async Task<bool> RecordFailureAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery,
        AccountedFailure failure
    )
    {
        await using var command = SqlServerSql.Command(connection, transaction, "");
        string available = SqlServerSql.FailureParameters(command, failure);
        command.CommandText = $"""
            UPDATE {table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqlServerSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter = 1 THEN {SqlServerSql.Now} ELSE NULL END,
                available_at = {available}
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND processed_at IS NULL AND dead_lettered_at IS NULL
            """;
        InboxRows.IdentityParameters(
            command,
            subscriptionKey,
            delivery.ProducerKey,
            delivery.MessageId
        );
        return await SqlServerSql.ExecuteCountAsync(command, CancellationToken.None) == 1;
    }
}
