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
        string producerKey,
        Guid messageId
    )
    {
        SqlServerSql.Parameter(command, "subscription", subscriptionKey);
        SqlServerSql.Parameter(command, "producer", producerKey);
        SqlServerSql.Parameter(command, "id", messageId);
    }
}
