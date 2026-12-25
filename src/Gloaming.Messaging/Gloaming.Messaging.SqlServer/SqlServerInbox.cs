using System.Data;
using System.Data.Common;
using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging.SqlServer;

/// <summary>SQL Server intake into one inbox table, on the caller's transaction.</summary>
/// <remarks>
/// Inserts the delivery, or compares it with the retained one under the same subscription, producer
/// and message identity. The caller commits. The object holds only the table identity and opens no
/// connection, so it can be constructed directly or registered with
/// <see cref="SqlServerInboxServiceCollectionExtensions.AddSqlServerInbox{TStore}"/>.
/// Intake locks the identity's key range until the caller's transaction ends, so two
/// transactions that each take intakes of distinct identities can deadlock. With
/// <c>READ_COMMITTED_SNAPSHOT</c> off, a duplicate's intake can also deadlock with retention of the
/// same receipt. SQL Server then ends one of the two with error 1205, and the caller decides whether
/// to retry.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class SqlServerInbox<TStore> : IInbox<TStore>
{
    private readonly InboxRows storage;
    private readonly int maximumPayloadBytes;

    /// <summary>Binds intake to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="SqlServerMessagingSchema.CreateInboxTableSql"/>.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a payload can have;
    /// intake refuses a larger one.</param>
    /// <exception cref="ArgumentException">A name is longer than 128 characters.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> is not
    /// positive.</exception>
    public SqlServerInbox(
        StorageTable table,
        int maximumPayloadBytes = JsonAdmission.DefaultMaximumBytes
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPayloadBytes);

        storage = new(table);
        this.maximumPayloadBytes = maximumPayloadBytes;
    }

    /// <inheritdoc />
    /// <exception cref="DBConcurrencyException">The insert found a retained row that the following
    /// read could not see.</exception>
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
        SqlServerSql.RequireTransaction(transaction, "Inbox intake", readCommitted: true);

        // UPDLOCK, HOLDLOCK takes a key-range lock on the identity, held until the caller's
        // transaction ends: a concurrent intake of the same identity waits for this one and then
        // sees its row, and retention cannot delete the retained row before the comparison reads
        // it. No unique violation is raised or classified. Two deadlocks (error 1205) are possible,
        // which the README documents: intakes of distinct identities in crossing key gaps, and, with
        // READ_COMMITTED_SNAPSHOT off, a duplicate's intake beside retention of the same receipt.
        await using (
            var insert = SqlServerSql.Command(
                transaction,
                $"""
                INSERT INTO {storage.Table}
                  (subscription_key, producer_key, message_id, message_name, schema_version, payload,
                   tenant_key, correlation_id, causation_id, trace_parent, trace_state)
                SELECT @subscription, @producer, @id, @name, @schema, @payload,
                       @tenant, @correlation, @causation, @traceParent, @traceState
                WHERE NOT EXISTS (
                    SELECT 1 FROM {storage.Table} WITH (UPDLOCK, HOLDLOCK)
                    WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                )
                """
            )
        )
        {
            InboxRows.EnvelopeParameters(insert, subscriptionKey, message);
            if (await SqlServerSql.ExecuteCountAsync(insert, cancellationToken) == 1)
                return InboxReceiveResult.Queued;
        }

        // Compare business content only (RetainedIncoming.HasSameContent): a retry may carry a
        // different transport span, and the first committed intake retains its diagnostic context.
        await using var compare = SqlServerSql.Command(
            transaction,
            $"""
            SELECT {InboxRows.RetainedColumns}
            FROM {storage.Table}
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
            """
        );
        InboxRows.IdentityParameters(
            compare,
            subscriptionKey,
            message.ProducerKey,
            message.MessageId
        );
        RetainedIncoming retained;
        await using (
            var reader = await DatabaseCancellation.RunAsync(
                compare.ExecuteReaderAsync,
                cancellationToken
            )
        )
        {
            if (!await DatabaseCancellation.RunAsync(reader.ReadAsync, cancellationToken))
                throw new DBConcurrencyException(
                    "Inbox intake found a retained receipt that it could not read. Review SELECT visibility for the caller's login."
                );

            retained = InboxRows.Retained(reader);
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
