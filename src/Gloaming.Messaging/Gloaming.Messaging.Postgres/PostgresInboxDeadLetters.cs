using System.Data.Common;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL dead-letter inspection and operator retry for one inbox table.</summary>
/// <remarks>
/// Every operation runs SQL on the caller's transaction; the caller commits. Reads see the rows the
/// connection's login can see under PostgreSQL grants and row-level security; EF query filters don't
/// apply. Authorize each call in consumer code. Construct it directly or register it with
/// <see cref="PostgresInboxServiceCollectionExtensions.AddPostgresInboxDeadLetters{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class PostgresInboxDeadLetters<TStore> : IInboxDeadLetters<TStore>
{
    private const string Operation = "Inbox dead-letter operations";
    private const string Columns = """
        subscription_key, producer_key, message_id, receipt_id, message_name, schema_version,
        revision, failure_count, failures_since_redrive, received_at, dead_lettered_at,
        last_failure_code, last_failed_at, redrive_count, last_redriven_at
        """;

    private readonly string table;
    private readonly StorageTable identity;

    /// <summary>Binds the operations to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresInboxDeadLetters(StorageTable table)
    {
        ArgumentNullException.ThrowIfNull(table);

        this.table = PostgresSql.Quote(table);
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
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(producerKey);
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
        PostgresSql.RequireTransaction(transaction, Operation, readCommitted: false);

        await using var command = DeadLetters(transaction, subscriptionKey, producerKey);
        command.CommandText += DeadLetterPager.Page(command, request);
        var (items, next) = await DeadLetterPager.ReadAsync(
            command,
            request,
            Read,
            item => (item.DeadLetteredAt, item.MessageId),
            cancellationToken
        );
        return new(items, next);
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
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(producerKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        cancellationToken.ThrowIfCancellationRequested();
        PostgresSql.RequireTransaction(transaction, Operation, readCommitted: false);

        await using var command = DeadLetters(transaction, subscriptionKey, producerKey);
        command.CommandText += " AND message_id = @id";
        PostgresSql.Parameter(command, "id", messageId);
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
        ArgumentException.ThrowIfNullOrWhiteSpace(subscriptionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(producerKey);
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(expectedReceiptId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        cancellationToken.ThrowIfCancellationRequested();
        PostgresSql.RequireTransaction(transaction, Operation, readCommitted: false);

        await using var command = PostgresSql.Command(
            transaction,
            $"""
            UPDATE {table}
            SET dead_lettered_at = NULL, available_at = clock_timestamp(), failures_since_redrive = 0,
                revision = revision + 1, redrive_count = redrive_count + 1, last_redriven_at = clock_timestamp()
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND receipt_id = @receipt AND revision = @revision AND processed_at IS NULL AND dead_lettered_at IS NOT NULL
            """
        );
        PostgresSql.Parameter(command, "subscription", subscriptionKey);
        PostgresSql.Parameter(command, "producer", producerKey);
        PostgresSql.Parameter(command, "id", messageId);
        PostgresSql.Parameter(command, "receipt", expectedReceiptId);
        PostgresSql.Parameter(command, "revision", expectedRevision);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        return changed == 1 ? InboxRetryResult.Retried : InboxRetryResult.NotApplied;
    }

    private DbCommand DeadLetters(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey
    )
    {
        var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT {Columns} FROM {table}
            WHERE subscription_key = @subscription AND producer_key = @producer
                AND processed_at IS NULL AND dead_lettered_at IS NOT NULL
            """
        );
        PostgresSql.Parameter(command, "subscription", subscriptionKey);
        PostgresSql.Parameter(command, "producer", producerKey);
        return command;
    }

    private static InboxDeadLetter Read(DbDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetInt64(6),
            reader.GetInt64(7),
            reader.GetInt64(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetString(11),
            reader.GetFieldValue<DateTimeOffset>(12),
            reader.GetInt64(13),
            PostgresSql.Time(reader, 14)
        );
}
