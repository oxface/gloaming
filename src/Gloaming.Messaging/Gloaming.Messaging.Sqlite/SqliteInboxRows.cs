using System.Data;
using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

// The inbox statements shared by intake and the processing step, bound to one table.
internal sealed class SqliteInboxRows(StorageTable table)
{
    internal string Table { get; } = SqliteSql.Quote(table);

    // The envelope columns are read as text and decoded afterwards, so a retained row that the
    // current reader cannot materialize is still selected, and is dead-lettered under the write
    // lock instead of being selected first again after every rollback.
    internal sealed record SelectedDelivery(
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
                Json,
                TenantKey,
                CorrelationId,
                CausationId,
                TraceParent,
                TraceState
            );
    }

    // Takes the write lock first: the step then holds the delivery, as the only writer, until the
    // caller's commit or rollback.
    internal async Task<SelectedDelivery?> SelectNextAsync(
        DbTransaction transaction,
        string subscriptionKey,
        CancellationToken cancellationToken
    )
    {
        await SqliteSql.TakeWriteLockAsync(transaction, Table, cancellationToken);
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            SELECT producer_key, message_id, failure_count, failures_since_redrive,
                message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state
            FROM {Table}
            WHERE subscription_key = @subscription AND processed_at IS NULL AND dead_lettered_at IS NULL
                AND available_at <= {SqliteSql.Now}
            ORDER BY available_at, received_at, producer_key, message_id
            LIMIT 1
            """
        );
        SqliteSql.Parameter(command, "subscription", subscriptionKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new SelectedDelivery(
            reader.GetString(0),
            SqliteSql.Id(reader, 1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetString(6),
            SqliteSql.Text(reader, 7),
            SqliteSql.Text(reader, 8),
            SqliteSql.Text(reader, 9),
            SqliteSql.Text(reader, 10),
            SqliteSql.Text(reader, 11)
        );
    }

    internal async Task CompleteAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {Table} SET processed_at = {SqliteSql.Now}, revision = revision + 1
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        IdentityParameters(command, subscriptionKey, message.ProducerKey, message.MessageId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DBConcurrencyException(
                "The selected inbox delivery disappeared or completed outside its supported lifecycle."
            );
    }

    internal async Task RecordFailureAsync(
        DbTransaction transaction,
        string subscriptionKey,
        SelectedDelivery delivery,
        InboxFailureDecision decision,
        CancellationToken cancellationToken
    )
    {
        var failure = MessagingFailureRules.Normalize(decision);

        await using var command = SqliteSql.Command(
            transaction,
            $"""
            UPDATE {Table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqliteSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter THEN {SqliteSql.Now} ELSE NULL END,
                available_at = CASE WHEN @deadLetter THEN available_at ELSE {SqliteSql.Now} + @delay END
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        IdentityParameters(command, subscriptionKey, delivery.ProducerKey, delivery.MessageId);
        SqliteSql.FailureParameters(command, failure);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DBConcurrencyException(
                "The selected inbox delivery left its supported lifecycle before failure accounting."
            );
    }

    internal static void EnvelopeParameters(
        DbCommand command,
        string subscriptionKey,
        IncomingMessage message
    )
    {
        IdentityParameters(command, subscriptionKey, message.ProducerKey, message.MessageId);
        SqliteSql.Parameter(command, "name", message.MessageName);
        SqliteSql.Parameter(command, "schema", message.SchemaVersion);
        SqliteSql.Parameter(command, "payload", message.Payload.GetRawText());
        SqliteSql.Parameter(command, "tenant", message.TenantKey);
        SqliteSql.Parameter(command, "correlation", message.CorrelationId);
        SqliteSql.Parameter(command, "causation", message.CausationId);
        SqliteSql.Parameter(command, "traceParent", message.TraceParent);
        SqliteSql.Parameter(command, "traceState", message.TraceState);
    }

    private static void IdentityParameters(
        DbCommand command,
        string subscriptionKey,
        string producerKey,
        Guid messageId
    )
    {
        SqliteSql.Parameter(command, "subscription", subscriptionKey);
        SqliteSql.Parameter(command, "producer", producerKey);
        SqliteSql.Parameter(command, "id", messageId);
    }
}
