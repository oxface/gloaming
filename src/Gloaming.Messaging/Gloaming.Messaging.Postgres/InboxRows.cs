using System.Data.Common;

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
}
