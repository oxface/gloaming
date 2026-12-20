using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite dead-letter inspection and operator retry for one inbox table.</summary>
/// <remarks>
/// Every operation runs SQL on the caller's transaction; the caller commits. SQLite has no grants or
/// row security, so reads see every row of the lane: authorize each call in consumer code. Construct
/// it directly or register it with
/// <see cref="SqliteInboxServiceCollectionExtensions.AddSqliteInboxDeadLetters{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqliteInboxDeadLetters<TStore> : IInboxDeadLetters<TStore>
{
    private const string Operation = "Inbox dead-letter operations";
    private const string Columns = """
        subscription_key, producer_key, message_id, receipt_id, message_name, schema_version,
        revision, failure_count, failures_since_redrive, received_at, dead_lettered_at,
        last_failure_code, last_failed_at, redrive_count, last_redriven_at
        """;

    private readonly StorageTable identity;
    private readonly string table;

    /// <summary>Binds the operations to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table.</param>
    public SqliteInboxDeadLetters(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        this.table = SqliteSql.Quote(table);
        identity = table;
    }

    /// <inheritdoc />
    public async Task<InboxDeadLetterPage> ListAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        InboxDeadLetterQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));
        ArgumentNullException.ThrowIfNull(query);

        var request = DeadLetterPageRequest.Admit(
            "inbox",
            identity,
            [subscriptionKey, producerKey],
            query.PageSize,
            query.FailureCode,
            query.After
        );
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, Operation);

        await using var command = DeadLetters(transaction, subscriptionKey, producerKey);
        command.CommandText += SqliteDeadLetterPages.Page(command, request);
        var page = await SqliteDeadLetterPages.ReadAsync(command, request, Read, cancellationToken);
        return new(page.Items, page.NextCursor);
    }

    /// <inheritdoc />
    public async Task<InboxDeadLetter?> GetAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, Operation);

        await using var command = DeadLetters(transaction, subscriptionKey, producerKey);
        command.CommandText += " AND message_id = @id";
        SqliteSql.Parameter(command, "id", messageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <inheritdoc />
    public async Task<InboxRetryResult> RetryAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(expectedReceiptId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, Operation);

        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {table}
            SET dead_lettered_at = NULL, available_at = {SqliteSql.Now}, failures_since_redrive = 0,
                revision = revision + 1, redrive_count = redrive_count + 1, last_redriven_at = {SqliteSql.Now}
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND receipt_id = @receipt AND revision = @revision AND processed_at IS NULL AND dead_lettered_at IS NOT NULL
            """
        );
        SqliteSql.Parameter(command, "subscription", subscriptionKey);
        SqliteSql.Parameter(command, "producer", producerKey);
        SqliteSql.Parameter(command, "id", messageId);
        SqliteSql.Parameter(command, "receipt", expectedReceiptId);
        SqliteSql.Parameter(command, "revision", expectedRevision);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        return changed == 1 ? InboxRetryResult.Retried : InboxRetryResult.NotApplied;
    }

    private DbCommand DeadLetters(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey
    )
    {
        var command = SqliteSql.Command(
            transaction,
            $"""
            SELECT {Columns} FROM {table}
            WHERE subscription_key = @subscription AND producer_key = @producer
                AND processed_at IS NULL AND dead_lettered_at IS NOT NULL
            """
        );
        SqliteSql.Parameter(command, "subscription", subscriptionKey);
        SqliteSql.Parameter(command, "producer", producerKey);
        return command;
    }

    private static InboxDeadLetter Read(DbDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            SqliteSql.Id(reader, 2),
            SqliteSql.Id(reader, 3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            SqliteSql.Time(reader, 9),
            SqliteSql.Time(reader, 10),
            reader.GetString(11),
            SqliteSql.Time(reader, 12),
            reader.GetInt64(13),
            SqliteSql.OptionalTime(reader, 14)
        );
}
