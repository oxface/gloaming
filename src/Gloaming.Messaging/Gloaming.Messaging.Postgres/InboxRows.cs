using System.Data;
using System.Data.Common;
using System.Text.Json;
using Gloaming.Json;

namespace Gloaming.Messaging.Postgres;

// The inbox statements shared by intake, the processing step and retention, bound to one table.
internal sealed class InboxRows(StorageTable table)
{
    internal string Table { get; } = PostgresSql.Quote(table);

    // The envelope columns are read as text and decoded afterwards, so a retained row that the
    // current reader cannot materialize is still selected and locked, and is dead-lettered under
    // that lock instead of being selected first again after every rollback.
    internal sealed record LockedDelivery(
        string ProducerKey,
        Guid MessageId,
        long FailureCount,
        long FailuresSinceRedrive,
        string MessageName,
        int SchemaVersion,
        string Json,
        string? TenantKey,
        string? CorrelationId,
        string? CausationId,
        string? TraceParent,
        string? TraceState
    )
    {
        internal IncomingMessage Decode() =>
            RetainedEnvelope.Incoming(
                MessageId,
                ProducerKey,
                MessageName,
                SchemaVersion,
                JsonbRendering.Compact(Json),
                TenantKey,
                CorrelationId,
                CausationId,
                TraceParent,
                TraceState
            );
    }

    // The stable statement clock bounds the pending index scan; volatile clock_timestamp() would
    // read every delayed entry of the subscription on an idle poll.
    internal async Task<LockedDelivery?> LockNextAsync(
        DbTransaction transaction,
        string subscriptionKey,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            SELECT producer_key, message_id, failure_count, failures_since_redrive,
                message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state
            FROM {Table}
            WHERE subscription_key = @subscription AND processed_at IS NULL AND dead_lettered_at IS NULL AND available_at <= statement_timestamp()
            ORDER BY available_at, received_at, producer_key, message_id
            FOR UPDATE SKIP LOCKED LIMIT 1
            """
        );
        PostgresSql.Parameter(command, "subscription", subscriptionKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new LockedDelivery(
            reader.GetString(0),
            reader.GetGuid(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11)
        );
    }

    internal async Task CompleteAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken
    )
    {
        await using var command = PostgresSql.Command(
            transaction,
            $"""
            UPDATE {Table} SET processed_at = clock_timestamp(), revision = revision + 1
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        IdentityParameters(command, subscriptionKey, message);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DBConcurrencyException(
                "The locked inbox delivery disappeared or completed outside its supported lifecycle."
            );
    }

    internal async Task RecordFailureAsync(
        DbTransaction transaction,
        string subscriptionKey,
        LockedDelivery delivery,
        InboxFailureDecision decision,
        CancellationToken cancellationToken
    )
    {
        var failure = MessagingFailureRules.Normalize(decision);

        await using var command = PostgresSql.Command(
            transaction,
            $"""
            UPDATE {Table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = clock_timestamp(), last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter THEN clock_timestamp() ELSE NULL END,
                available_at = CASE WHEN @deadLetter THEN available_at ELSE clock_timestamp() + @delay END
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        IdentityParameters(command, subscriptionKey, delivery.ProducerKey, delivery.MessageId);
        PostgresSql.FailureParameters(command, failure);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DBConcurrencyException(
                "The locked inbox delivery left its supported lifecycle before failure accounting."
            );
    }

    internal static void EnvelopeParameters(
        DbCommand command,
        string subscriptionKey,
        IncomingMessage message
    )
    {
        IdentityParameters(command, subscriptionKey, message);
        PostgresSql.Parameter(command, "name", message.MessageName);
        PostgresSql.Parameter(command, "schema", message.SchemaVersion);
        PostgresSql.Parameter(command, "payload", message.Payload.GetRawText());
        PostgresSql.Parameter(command, "tenant", message.TenantKey);
        PostgresSql.Parameter(command, "correlation", message.CorrelationId);
        PostgresSql.Parameter(command, "causation", message.CausationId);
        PostgresSql.Parameter(command, "traceParent", message.TraceParent);
        PostgresSql.Parameter(command, "traceState", message.TraceState);
    }

    private static void IdentityParameters(
        DbCommand command,
        string subscriptionKey,
        IncomingMessage message
    ) => IdentityParameters(command, subscriptionKey, message.ProducerKey, message.MessageId);

    private static void IdentityParameters(
        DbCommand command,
        string subscriptionKey,
        string producerKey,
        Guid messageId
    )
    {
        PostgresSql.Parameter(command, "subscription", subscriptionKey);
        PostgresSql.Parameter(command, "producer", producerKey);
        PostgresSql.Parameter(command, "id", messageId);
    }
}
