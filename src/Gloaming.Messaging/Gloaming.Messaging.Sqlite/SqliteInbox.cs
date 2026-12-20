using System.Data;
using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging.Sqlite;

/// <summary>SQLite intake into one inbox table, on the caller's transaction.</summary>
/// <remarks>
/// Inserts the delivery, or compares it with the retained one under the same subscription, producer
/// and message identity. The insert is the first statement and a write, so intake holds the database
/// write lock from then on and no concurrent intake or retention can change the row it compares. The
/// caller commits. The object holds only the table identity and opens no connection, so it can be
/// constructed directly or registered with
/// <see cref="SqliteInboxServiceCollectionExtensions.AddSqliteInbox{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqliteInbox<TStore> : IInbox<TStore>
{
    private readonly SqliteInboxRows storage;
    private readonly int maximumPayloadBytes;

    /// <summary>Binds intake to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="SqliteMessagingSchema.CreateInboxTableSql"/>.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a payload can have;
    /// intake refuses a larger one.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> is not
    /// positive.</exception>
    public SqliteInbox(
        StorageTable table,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes
    )
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadBytes);

        storage = new(table);
        this.maximumPayloadBytes = maximumPayloadBytes;
    }

    /// <inheritdoc />
    /// <exception cref="DBConcurrencyException">The insert found a retained row that the comparison
    /// then could not read, which the write lock rules out unless another process changed the
    /// database file outside SQLite's locking.</exception>
    public async Task<InboxReceiveResult> ReceiveAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        MessagingStorageRules.AdmitKey(subscriptionKey, nameof(subscriptionKey));
        ArgumentNullException.ThrowIfNull(message);
        JsonAdmission.AdmitSize(message.Payload, "message payload", maximumPayloadBytes);
        cancellationToken.ThrowIfCancellationRequested();
        SqliteSql.RequireTransaction(transaction, "Inbox intake");

        await using var insert = SqliteSql.Command(
            transaction,
            $"""
            INSERT INTO {storage.Table}
              (subscription_key, producer_key, message_id, receipt_id, message_name, schema_version,
               payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state)
            VALUES (@subscription, @producer, @id, @receipt, @name, @schema, json(@payload),
                    @tenant, @correlation, @causation, @traceParent, @traceState)
            ON CONFLICT (subscription_key, producer_key, message_id) DO NOTHING
            RETURNING message_id
            """
        );
        SqliteInboxRows.EnvelopeParameters(insert, subscriptionKey, message);
        SqliteSql.Parameter(insert, "receipt", Guid.NewGuid());
        if (await insert.ExecuteScalarAsync(cancellationToken) is not null)
            return InboxReceiveResult.Queued;

        // Compare business content only (RetainedIncoming.HasSameContent): a retry may carry a
        // different transport span, and the first committed intake retains its diagnostic context.
        await using var compare = SqliteSql.Command(
            transaction,
            $"""
            SELECT {SqliteInboxRows.RetainedColumns}
            FROM {storage.Table}
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
            """
        );
        SqliteInboxRows.IdentityParameters(
            compare,
            subscriptionKey,
            message.ProducerKey,
            message.MessageId
        );
        RetainedIncoming retained;
        await using (var reader = await compare.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new DBConcurrencyException(
                    "Inbox intake found a retained receipt it could not read under the database write lock."
                );

            retained = SqliteInboxRows.Retained(reader);
        }

        return retained.HasSameContent(message)
            ? InboxReceiveResult.AlreadyReceived
            : throw new InboxMessageConflictException(
                subscriptionKey,
                message.ProducerKey,
                message.MessageId
            );
    }
}
