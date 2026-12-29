using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Messaging.StorageAuthoring;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Postgres;

/// <summary>Processes the deliveries of one PostgreSQL inbox table, in the caller's
/// transaction.</summary>
/// <remarks>
/// <see cref="InboxProcessor{TStore}"/> holds the step; this class issues its PostgreSQL
/// statements. The caller begins a ReadCommitted transaction, passes it with the subscription's
/// handler and commits when a result returns. The object holds the table identity, retry delay
/// and failure policy and opens no connection, so it can be constructed directly or registered with
/// <see cref="PostgresInboxServiceCollectionExtensions.AddPostgresInboxProcessor{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class PostgresInboxProcessor<TStore> : InboxProcessor<TStore>
{
    private readonly string _table;

    /// <summary>Binds processing to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="PostgresMessagingSchema.CreateInboxTableSql"/>.</param>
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
    /// <exception cref="ArgumentException">A table name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryDelay"/> is negative.</exception>
    public PostgresInboxProcessor(
        StorageTable table,
        TimeSpan retryDelay,
        IInboxFailurePolicy<TStore>? failurePolicy = null,
        ILogger? logger = null
    )
        : base(retryDelay, failurePolicy, logger)
    {
        _table = PostgresSql.Quote(table);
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
        // The stable statement clock bounds the pending index scan; volatile clock_timestamp()
        // would read every delayed entry of the subscription on an idle poll. The size is a number
        // in the text, because PostgreSQL can't estimate a LIMIT that is a parameter of a generic
        // plan.
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT {PostgresInboxRows.RetainedColumns}
            FROM {_table}
            WHERE subscription_key = @subscription AND processed_at IS NULL AND dead_lettered_at IS NULL AND available_at <= statement_timestamp()
            ORDER BY available_at, received_at, producer_key, message_id
            FOR UPDATE SKIP LOCKED LIMIT {batchSize}
            """
        );
        PostgresSql.Parameter(command, "subscription", subscriptionKey);
        return await DriverRows.ReadAsync(command, PostgresInboxRows.Retained, cancellationToken);
    }

    /// <inheritdoc />
    protected override async Task<bool> CompleteAsync(
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery
    )
    {
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            UPDATE {_table} SET processed_at = clock_timestamp(), revision = revision + 1
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        PostgresInboxRows.IdentityParameters(
            command,
            subscriptionKey,
            delivery.ProducerKey,
            delivery.MessageId
        );
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
    }

    /// <inheritdoc />
    protected override async Task<bool> RecordFailureAsync(
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery,
        AccountedFailure failure
    )
    {
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            UPDATE {_table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = statement_timestamp(), last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter THEN statement_timestamp() ELSE NULL END,
                available_at = CASE WHEN @deadLetter THEN available_at ELSE statement_timestamp() + @delay END
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        PostgresInboxRows.IdentityParameters(
            command,
            subscriptionKey,
            delivery.ProducerKey,
            delivery.MessageId
        );
        PostgresSql.FailureParameters(command, failure);
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
    }
}
