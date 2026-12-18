using System.Data;
using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

// The inbox statements shared by intake, the processing step and retention, bound to one table.
internal sealed class InboxRows(StorageTable table)
{
    internal string Table { get; } = SqlServerSql.Quote(table);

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
                Json,
                TenantKey,
                CorrelationId,
                CausationId,
                TraceParent,
                TraceState
            );
    }

    // UPDLOCK holds the delivery until the caller's transaction ends and READPAST skips the
    // deliveries other steps hold. The pending index has the ORDER BY's key order after the
    // subscription, so the scan stops at the first row it can lock.
    internal async Task<LockedDelivery?> LockNextAsync(
        DbTransaction transaction,
        string subscriptionKey,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            SELECT TOP (1) producer_key, message_id, failure_count, failures_since_redrive,
                message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state
            FROM {Table} WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE subscription_key = @subscription AND processed_at IS NULL AND dead_lettered_at IS NULL AND available_at <= {SqlServerSql.Now}
            ORDER BY available_at, received_at, producer_key, message_id
            """
        );
        SqlServerSql.Parameter(command, "subscription", subscriptionKey);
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
            SqlServerSql.Text(reader, 7),
            SqlServerSql.Text(reader, 8),
            SqlServerSql.Text(reader, 9),
            SqlServerSql.Text(reader, 10),
            SqlServerSql.Text(reader, 11)
        );
    }

    internal async Task CompleteAsync(
        DbTransaction transaction,
        string subscriptionKey,
        IncomingMessage message,
        CancellationToken cancellationToken
    )
    {
        await using var command = SqlServerSql.Command(
            transaction,
            $"""
            UPDATE {Table} SET processed_at = {SqlServerSql.Now}, revision = revision + 1
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id AND processed_at IS NULL AND dead_lettered_at IS NULL
            """
        );
        IdentityParameters(command, subscriptionKey, message);
        if (await SqlServerSql.ExecuteCountAsync(command, cancellationToken) != 1)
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

        await using var command = SqlServerSql.Command(transaction, "");
        string available = SqlServerSql.FailureParameters(command, failure);
        command.CommandText = $"""
            UPDATE {Table}
            SET failure_count = failure_count + 1, failures_since_redrive = failures_since_redrive + 1,
                revision = revision + 1, last_failed_at = {SqlServerSql.Now}, last_failure_code = @code,
                dead_lettered_at = CASE WHEN @deadLetter = 1 THEN {SqlServerSql.Now} ELSE NULL END,
                available_at = {available}
            WHERE subscription_key = @subscription AND producer_key = @producer AND message_id = @id
                AND processed_at IS NULL AND dead_lettered_at IS NULL
            """;
        IdentityParameters(command, subscriptionKey, delivery.ProducerKey, delivery.MessageId);
        if (await SqlServerSql.ExecuteCountAsync(command, cancellationToken) != 1)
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
        SqlServerSql.Parameter(command, "name", message.MessageName);
        SqlServerSql.Parameter(command, "schema", message.SchemaVersion);
        SqlServerSql.Parameter(command, "payload", message.Payload.GetRawText());
        SqlServerSql.Parameter(command, "tenant", message.TenantKey);
        SqlServerSql.Parameter(command, "correlation", message.CorrelationId);
        SqlServerSql.Parameter(command, "causation", message.CausationId);
        SqlServerSql.Parameter(command, "traceParent", message.TraceParent);
        SqlServerSql.Parameter(command, "traceState", message.TraceState);
    }

    internal static void IdentityParameters(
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
        SqlServerSql.Parameter(command, "subscription", subscriptionKey);
        SqlServerSql.Parameter(command, "producer", producerKey);
        SqlServerSql.Parameter(command, "id", messageId);
    }
}
