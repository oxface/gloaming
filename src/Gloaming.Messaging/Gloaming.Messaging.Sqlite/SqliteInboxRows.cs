using System.Data.Common;

namespace Gloaming.Messaging.Sqlite;

// The inbox table and envelope parameters that intake and the processing step share.
internal sealed class SqliteInboxRows(StorageTable table)
{
    internal string Table { get; } = SqliteSql.Quote(table);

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

    internal static void IdentityParameters(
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

    // The columns of a retained delivery, in the order Retained reads them.
    internal const string RetainedColumns = """
        producer_key, message_id, failure_count, failures_since_redrive, message_name,
        schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state
        """;

    internal static RetainedIncoming Retained(DbDataReader reader, string table) =>
        new(
            reader.GetString(0),
            SqliteSql.Id(reader, 1, table),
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
