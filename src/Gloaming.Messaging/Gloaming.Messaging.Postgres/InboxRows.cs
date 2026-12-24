using System.Data.Common;
using Gloaming.Json;

namespace Gloaming.Messaging.Postgres;

// The inbox table and envelope parameters that intake and the processing step share.
internal sealed class InboxRows(StorageTable table)
{
    internal string Table { get; } = PostgresSql.Quote(table);

    internal static void EnvelopeParameters(
        DbCommand command,
        string subscriptionKey,
        IncomingMessage message
    )
    {
        IdentityParameters(command, subscriptionKey, message.ProducerKey, message.MessageId);
        PostgresSql.Parameter(command, "name", message.MessageName);
        PostgresSql.Parameter(command, "schema", message.SchemaVersion);
        PostgresSql.Parameter(command, "payload", message.Payload.GetRawText());
        PostgresSql.Parameter(command, "tenant", message.TenantKey);
        PostgresSql.Parameter(command, "correlation", message.CorrelationId);
        PostgresSql.Parameter(command, "causation", message.CausationId);
        PostgresSql.Parameter(command, "traceParent", message.TraceParent);
        PostgresSql.Parameter(command, "traceState", message.TraceState);
    }

    internal static void IdentityParameters(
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

    // The columns of a retained delivery, in the order Retained reads them.
    internal const string RetainedColumns = """
        producer_key, message_id, failure_count, failures_since_redrive, message_name,
        schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state
        """;

    internal static RetainedIncoming Retained(DbDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetGuid(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetInt32(5),
            JsonText.Compact(reader.GetString(6)),
            PostgresSql.Text(reader, 7),
            PostgresSql.Text(reader, 8),
            PostgresSql.Text(reader, 9),
            PostgresSql.Text(reader, 10),
            PostgresSql.Text(reader, 11)
        );
}
