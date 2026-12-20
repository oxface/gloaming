using System.Data;
using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL intake into one inbox table, on the caller's transaction.</summary>
/// <remarks>
/// Inserts the delivery, or compares it with the retained one under the same subscription, producer
/// and message identity. The caller commits. The object holds only the table identity and opens no
/// connection, so it can be constructed directly or registered with
/// <see cref="PostgresInboxServiceCollectionExtensions.AddPostgresInbox{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class PostgresInbox<TStore> : IInbox<TStore>
{
    private readonly InboxRows storage;
    private readonly int maximumPayloadBytes;

    /// <summary>Binds intake to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="PostgresMessagingSchema.CreateInboxTableSql"/>.</param>
    /// <param name="maximumPayloadBytes">The most UTF-8 bytes of JSON text a payload can have;
    /// intake refuses a larger one.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumPayloadBytes"/> is not
    /// positive.</exception>
    public PostgresInbox(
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
    /// <exception cref="DBConcurrencyException">Three insert and compare observations saw neither a new
    /// row nor a retained one, for example under concurrent retention or row security that hides the
    /// retained row.</exception>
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
        PostgresSql.RequireTransaction(transaction, "Inbox intake", readCommitted: true);

        // A missing comparison row can be concurrent retention or an RLS-hidden key. Recheck
        // finitely: command timeouts alone cannot bound repeated successful empty statements.
        for (int observation = 0; observation < 3; observation++)
        {
            await using var insert = PostgresSql.Command(
                transaction,
                $"""
                INSERT INTO {storage.Table}
                  (subscription_key, producer_key, message_id, message_name, schema_version, payload,
                   tenant_key, correlation_id, causation_id, trace_parent, trace_state)
                VALUES (@subscription, @producer, @id, @name, @schema, CAST(@payload AS jsonb),
                        @tenant, @correlation, @causation, @traceParent, @traceState)
                ON CONFLICT (subscription_key, producer_key, message_id) DO NOTHING
                RETURNING message_id
                """
            );
            InboxRows.EnvelopeParameters(insert, subscriptionKey, message);
            if (await insert.ExecuteScalarAsync(cancellationToken) is not null)
                return InboxReceiveResult.Queued;

            // Compare business content only: a retry may carry a different transport span.
            // The first committed intake retains its diagnostic context.
            // INSERT can wait for another writer to commit, then do nothing even though that row
            // was not visible when INSERT started. A separate ReadCommitted statement sees the
            // committed winner; a SELECT inside the same statement could still miss it.
            await using var compare = PostgresSql.Command(
                transaction,
                $"""
                SELECT message_name = @name AND schema_version = @schema AND payload = CAST(@payload AS jsonb)
                  AND tenant_key IS NOT DISTINCT FROM @tenant
                  AND correlation_id IS NOT DISTINCT FROM @correlation
                  AND causation_id IS NOT DISTINCT FROM @causation
                FROM {storage.Table}
                WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                """
            );

            InboxRows.EnvelopeParameters(compare, subscriptionKey, message);
            var sameEnvelope = await compare.ExecuteScalarAsync(cancellationToken);
            if (sameEnvelope is null)
                continue; // Retention removed the conflicting receipt; attempt a new intake.

            if (sameEnvelope is true)
                return InboxReceiveResult.AlreadyReceived;

            throw new InboxMessageConflictException(
                subscriptionKey,
                message.ProducerKey,
                message.MessageId
            );
        }

        throw new DBConcurrencyException(
            "Inbox intake could not observe the conflicting receipt after three insert/compare observations. Review native SELECT visibility or retry the caller-owned transaction after concurrent retention."
        );
    }
}
