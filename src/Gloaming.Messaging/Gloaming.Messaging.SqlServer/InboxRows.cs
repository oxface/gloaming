using System.Data.Common;

namespace Gloaming.Messaging.SqlServer;

// The inbox table and envelope parameters that intake and the processing step share.
internal sealed class InboxRows(StorageTable table)
{
    internal string Table { get; } = SqlServerSql.Quote(table);

    internal static void EnvelopeParameters(
        DbCommand command,
        string subscriptionKey,
        IncomingMessage message
    )
    {
        IdentityParameters(command, subscriptionKey, message.ProducerKey, message.MessageId);
        SqlServerSql.Parameter(command, "name", message.MessageName);
        SqlServerSql.Parameter(command, "schema", message.SchemaVersion);
        SqlServerSql.Parameter(command, "payload", SqlServerSql.Payload(message.Payload));
        SqlServerSql.Parameter(command, "tenant", message.TenantKey);
        SqlServerSql.Parameter(command, "correlation", message.CorrelationId);
        SqlServerSql.Parameter(command, "causation", message.CausationId);
        SqlServerSql.Parameter(command, "traceParent", message.TraceParent);
        SqlServerSql.Parameter(command, "traceState", message.TraceState);
    }

    internal static void IdentityParameters(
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

    // The columns of a retained delivery, in the order Retained reads them.
    internal const string RetainedColumns = """
        producer_key, message_id, failure_count, failures_since_redrive, message_name,
        schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state,
        received_at, receipt_id
        """;

    internal static RetainedIncoming Retained(DbDataReader reader) =>
        new(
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
        )
        {
            ReceivedAt = reader.GetFieldValue<DateTimeOffset>(12),
            ReceiptId = reader.GetGuid(13),
        };
}
