using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL dead-letter inspection, operator redrive and discard for one inbox table.</summary>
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

    private readonly string _table;
    private readonly StorageTable _identity;

    /// <summary>Binds the operations to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    public PostgresInboxDeadLetters(StorageTable table)
    {
        _table = PostgresSql.Quote(table);
        _identity = table;
    }

    /// <inheritdoc />
    public async Task<DeadLetterPage<InboxDeadLetter>> ListAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        DeadLetterQuery query,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));

        var request = DeadLetterPageRequest.Admit(
            "inbox",
            _identity,
            [subscriptionKey, producerKey],
            query
        );
        DriverTransaction.RequireOpen(transaction, Operation);

        await using var command = DeadLetters(transaction, subscriptionKey, producerKey);
        command.CommandText += PostgresDeadLetterPager.Page(command, request);
        return await PostgresDeadLetterPager.ReadAsync(command, request, Read, cancellationToken);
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
        DriverTransaction.RequireOpen(transaction, Operation);

        await using var command = DeadLetters(transaction, subscriptionKey, producerKey);
        command.CommandText += " AND message_id = @id";
        PostgresSql.Parameter(command, "id", messageId);
        var rows = await DriverRows.ReadAsync(command, Read, cancellationToken);
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <inheritdoc />
    public async Task<DeadLetterRedriveResult> RedriveAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        await using var command = OnObserved(
            transaction,
            $"""
            UPDATE {_table}
            SET dead_lettered_at = NULL, available_at = statement_timestamp(), failures_since_redrive = 0,
                revision = revision + 1, redrive_count = redrive_count + 1, last_redriven_at = statement_timestamp()
            """,
            subscriptionKey,
            producerKey,
            messageId,
            expectedReceiptId,
            expectedRevision
        );
        int changed = await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
        return changed == 1 ? DeadLetterRedriveResult.Redriven : DeadLetterRedriveResult.NotApplied;
    }

    /// <inheritdoc />
    public async Task<DeadLetterDiscardResult> DiscardAsync(
        DbTransaction transaction,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision,
        CancellationToken cancellationToken = default
    )
    {
        await using var command = OnObserved(
            transaction,
            $"DELETE FROM {_table}",
            subscriptionKey,
            producerKey,
            messageId,
            expectedReceiptId,
            expectedRevision
        );
        int changed = await DriverCallCancellation.ExecuteNonQueryAsync(command, cancellationToken);
        return changed == 1
            ? DeadLetterDiscardResult.Discarded
            : DeadLetterDiscardResult.NotApplied;
    }

    // The statement on the one dead letter that is still as the operator observed it: a redrive and a
    // discard apply under the same condition.
    private static DbCommand OnObserved(
        DbTransaction transaction,
        string statement,
        string subscriptionKey,
        string producerKey,
        Guid messageId,
        Guid expectedReceiptId,
        long expectedRevision
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        MessagingStorageRules.AdmitKey(producerKey, nameof(producerKey));
        ArgumentOutOfRangeException.ThrowIfEqual(messageId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(expectedReceiptId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedRevision);
        DriverTransaction.RequireOpen(transaction, Operation);

        var command = PostgresSql.Command(
            transaction,
            $"""
            {statement}
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND receipt_id = @receipt AND revision = @revision AND processed_at IS NULL AND dead_lettered_at IS NOT NULL
            """
        );
        PostgresSql.Parameter(command, "subscription", subscriptionKey);
        PostgresSql.Parameter(command, "producer", producerKey);
        PostgresSql.Parameter(command, "id", messageId);
        PostgresSql.Parameter(command, "receipt", expectedReceiptId);
        PostgresSql.Parameter(command, "revision", expectedRevision);
        return command;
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
            SELECT {Columns} FROM {_table}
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
            PostgresSql.OptionalTime(reader, 14)
        );
}
