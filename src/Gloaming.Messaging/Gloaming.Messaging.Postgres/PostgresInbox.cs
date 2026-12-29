using System.Data;
using System.Data.Common;
using Gloaming.AdoNet.StorageAuthoring;
using Gloaming.Json;

namespace Gloaming.Messaging.Postgres;

/// <summary>PostgreSQL intake into one inbox table, on the caller's transaction.</summary>
/// <remarks>
/// Inserts the delivery, or compares it with the stored one under the same subscription, producer
/// and message identity. The caller commits. The object holds only the table identity and opens no
/// connection, so it can be constructed directly or registered with
/// <see cref="PostgresInboxServiceCollectionExtensions.AddPostgresInbox{TStore}"/>.
/// </remarks>
/// <typeparam name="TStore">The key naming the module's inbox registration.</typeparam>
public sealed class PostgresInbox<TStore> : IInbox<TStore>
{
    // How often intake inserts and then compares before it gives up on a receipt it cannot read.
    private const int MaxIntakeObservations = 3;

    private readonly string _table;
    private readonly int _maxPayloadBytes;

    /// <summary>Binds intake to one inbox table without opening a connection.</summary>
    /// <param name="table">The inbox table, created from
    /// <see cref="PostgresMessagingSchema.CreateInboxTableSql"/>.</param>
    /// <param name="maxPayloadBytes">The most UTF-8 bytes of JSON text a payload can have;
    /// intake refuses a larger one.</param>
    /// <exception cref="ArgumentException">A name is longer than 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxPayloadBytes"/> is not
    /// positive.</exception>
    public PostgresInbox(StorageTable table, int maxPayloadBytes = JsonAdmission.DefaultMaxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);

        _table = PostgresSql.Quote(table);
        _maxPayloadBytes = maxPayloadBytes;
    }

    /// <inheritdoc />
    /// <exception cref="DBConcurrencyException">Three times in a row the insert added nothing and
    /// no stored row could then be read, for example under concurrent retention or row security
    /// that hides the row.</exception>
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
        JsonAdmission.AdmitSize(message.Payload, "message payload", _maxPayloadBytes);
        DriverTransaction.RequireReadCommitted(transaction, "Inbox intake");

        // A missing comparison row can be concurrent retention or an RLS-hidden key. Recheck
        // finitely: command timeouts alone cannot bound repeated successful empty statements.
        for (int observation = 0; observation < MaxIntakeObservations; observation++)
        {
            await using var insert = PostgresSql.Command(
                transaction,
                $"""
                INSERT INTO {_table}
                  (subscription_key, producer_key, message_id, message_name, schema_version, payload,
                   tenant_key, correlation_id, causation_id, trace_parent, trace_state)
                VALUES (@subscription, @producer, @id, @name, @schema, CAST(@payload AS jsonb),
                        @tenant, @correlation, @causation, @traceParent, @traceState)
                ON CONFLICT (subscription_key, producer_key, message_id) DO NOTHING
                RETURNING message_id
                """
            );
            PostgresInboxRows.EnvelopeParameters(insert, subscriptionKey, message);
            if (
                await DriverCallCancellation.ExecuteScalarAsync(insert, cancellationToken)
                is not null
            )
                return InboxReceiveResult.Queued;

            // Compare business content only (RetainedIncoming.HasSameContent): a retry may carry
            // another trace context, and the stored one stays. INSERT can wait for another writer
            // to commit and then do nothing although it could not see that row when it started. A
            // separate ReadCommitted statement sees it; a SELECT inside the same statement could
            // miss it.
            await using var compare = PostgresSql.Command(
                transaction,
                $"""
                SELECT {PostgresInboxRows.RetainedColumns}
                FROM {_table}
                WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                """
            );

            PostgresInboxRows.IdentityParameters(
                compare,
                subscriptionKey,
                message.ProducerKey,
                message.MessageId
            );
            var retained = await DriverRows.ReadAsync(
                compare,
                PostgresInboxRows.Retained,
                cancellationToken
            );
            if (retained.Count == 0)
                continue; // Retention removed the conflicting receipt; attempt a new intake.

            if (retained[0].HasSameContent(message))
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
