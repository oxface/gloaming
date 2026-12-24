using System.Data.Common;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Sqlite;

/// <summary>One SQLite inbox processing step from one inbox table, in the caller's transaction.</summary>
/// <remarks>
/// <see cref="InboxProcessor{TStore}"/> holds the step; this class issues its SQLite statements.
/// The step's first statement takes the database write lock, so the caller's transaction holds the
/// delivery as the only writer through the handler, completion and the caller's commit; every other
/// writer on the database, business writes included, waits up to its connection's busy timeout. Keep
/// handlers short. The caller begins the transaction, passes it with the subscription's handler and
/// commits when a result returns. The object holds the table identity, retry delay and failure
/// policy and opens no connection, so it can be constructed directly or registered with
/// <see cref="SqliteInboxServiceCollectionExtensions.AddSqliteInboxProcessor{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqliteInboxProcessor<TStore> : InboxProcessor<TStore>
{
    private readonly string table;

    /// <summary>Binds processing to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="SqliteMessagingSchema.CreateInboxTableSql"/>.</param>
    /// <param name="retryDelay">Nonnegative delay before a failed delivery is eligible again when
    /// there is no failure policy; zero makes it eligible at once. Other eligible work may proceed
    /// while the delivery waits.</param>
    /// <param name="failurePolicy">The consumer's policy for every subscription's handler and
    /// completion failures, or null to retry after <paramref name="retryDelay"/>.
    /// It is called after successful rollback to the savepoint, with the subscription key in
    /// <see cref="InboxFailure.SubscriptionKey"/>; unreadable retained envelopes bypass it.</param>
    /// <param name="logger">Records each failed attempt while its activity is current, or null.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retryDelay"/> is negative.</exception>
    public SqliteInboxProcessor(
        StorageTable table,
        TimeSpan retryDelay,
        IInboxFailurePolicy<TStore>? failurePolicy = null,
        ILogger? logger = null
    )
        : base(retryDelay, failurePolicy, logger)
    {
        this.table = SqliteSql.Quote(table);
    }

    /// <inheritdoc />
    protected override void RequireStep(DbTransaction transaction) =>
        SqliteSql.RequireTransaction(transaction, "Inbox processing");

    /// <inheritdoc />
    protected override async Task<RetainedIncoming?> LockNextAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        CancellationToken cancellationToken
    )
    {
        // Takes the write lock first: the step then holds the delivery, as the only writer, until
        // the caller's commit or rollback.
        await SqliteSql.TakeWriteLockAsync(transaction, table, "revision", cancellationToken);
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            SELECT {SqliteInboxRows.RetainedColumns}
            FROM {table}
            WHERE subscription_key = @subscription AND processed_at IS NULL AND dead_lettered_at IS NULL
                AND available_at <= {SqliteSql.Now}
            ORDER BY available_at, received_at, producer_key, message_id
            LIMIT 1
            """
        );
        SqliteSql.Parameter(command, "subscription", subscriptionKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? SqliteInboxRows.Retained(reader) : null;
    }

    /// <inheritdoc />
    protected override async Task<bool> CompleteAsync(
        DbConnection connection,
        DbTransaction transaction,
        string subscriptionKey,
        RetainedIncoming delivery
    )
    {
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {table} SET processed_at = {SqliteSql.Now}, revision = revision + 1
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        SqliteInboxRows.IdentityParameters(
            command,
            subscriptionKey,
            delivery.ProducerKey,
            delivery.MessageId
        );
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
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
        await using var command = SqliteSql.Command(
            connection,
            transaction,
            $"""
            UPDATE {table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqliteSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter THEN {SqliteSql.Now} ELSE NULL END,
                available_at = CASE WHEN @deadLetter THEN available_at ELSE {SqliteSql.Now} + @delay END
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        SqliteInboxRows.IdentityParameters(
            command,
            subscriptionKey,
            delivery.ProducerKey,
            delivery.MessageId
        );
        SqliteSql.FailureParameters(command, failure);
        return await command.ExecuteNonQueryAsync(CancellationToken.None) == 1;
    }
}
