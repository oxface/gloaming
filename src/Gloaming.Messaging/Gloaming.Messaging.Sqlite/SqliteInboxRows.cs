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
}
