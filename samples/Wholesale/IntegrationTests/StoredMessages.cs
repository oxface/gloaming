using Gloaming.Messaging;
using Gloaming.Messaging.TestSupport;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.Samples.Wholesale.Worker.Broker;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.IntegrationTests;

// Read-only views of a module's stored outbox and inbox rows, so proofs can assert stored state
// with LINQ. The module models no longer map these tables, so the rows are read with SQL on the
// context's own connection and transaction. The views apply no tenant filter: a proof that reads
// one tenant's rows says so with a predicate.
internal static class StoredMessages
{
    private const string OutboxColumns = """
        message_id AS "MessageId", destination AS "RouteKey", message_name AS "MessageName",
        schema_version AS "SchemaVersion", payload AS "Payload", tenant_key AS "TenantKey",
        correlation_id AS "CorrelationId", causation_id AS "CausationId",
        trace_parent AS "TraceParent", trace_state AS "TraceState", queued_at AS "QueuedAt",
        available_at AS "AvailableAt", dispatched_at AS "DispatchedAt",
        lease_token AS "LeaseToken", lease_until AS "LeaseUntil", attempts AS "Attempts",
        revision AS "Revision", failure_count AS "FailureCount",
        failures_since_redrive AS "FailuresSinceRedrive", last_failed_at AS "LastFailedAt",
        last_failure_code AS "LastFailureCode", dead_lettered_at AS "DeadLetteredAt",
        redrive_count AS "RedriveCount", last_redriven_at AS "LastRedrivenAt"
        """;

    private const string InboxColumns = """
        subscription_key AS "SubscriptionKey", producer_key AS "ProducerKey",
        message_id AS "MessageId", receipt_id AS "ReceiptId", message_name AS "MessageName",
        schema_version AS "SchemaVersion", payload AS "Payload", tenant_key AS "TenantKey",
        correlation_id AS "CorrelationId", causation_id AS "CausationId",
        trace_parent AS "TraceParent", trace_state AS "TraceState",
        received_at AS "ReceivedAt", available_at AS "AvailableAt",
        processed_at AS "ProcessedAt", revision AS "Revision", failure_count AS "FailureCount",
        failures_since_redrive AS "FailuresSinceRedrive", last_failed_at AS "LastFailedAt",
        last_failure_code AS "LastFailureCode", dead_lettered_at AS "DeadLetteredAt",
        redrive_count AS "RedriveCount", last_redriven_at AS "LastRedrivenAt"
        """;

    /// <summary>Every stored outbox row of the context's module.</summary>
    internal static IQueryable<OutboxRow> OutboxRows(this DbContext database) =>
        database.Database.SqlQueryRaw<OutboxRow>(Select(OutboxColumns, OutboxOf(database)));

    /// <summary>The stored outbox rows one tenant owns.</summary>
    internal static IQueryable<OutboxRow> OutboxRows(this DbContext database, string tenantKey) =>
        database.OutboxRows().Where(row => row.TenantKey == tenantKey);

    /// <summary>Every stored inbox row of the context's module.</summary>
    internal static IQueryable<InboxRow> InboxRows(this DbContext database) =>
        database.Database.SqlQueryRaw<InboxRow>(Select(InboxColumns, InboxOf(database)));

    /// <summary>The stored inbox rows one tenant owns.</summary>
    internal static IQueryable<InboxRow> InboxRows(this DbContext database, string tenantKey) =>
        database.InboxRows().Where(row => row.TenantKey == tenantKey);

    private static StorageTable OutboxOf(DbContext database) =>
        database switch
        {
            SalesDbContext or SalesOutboxDbContext => SalesDbContext.Outbox,
            InventoryDbContext => InventoryDbContext.Outbox,
            _ => throw new ArgumentException(
                $"{database.GetType().Name} has no known outbox.",
                nameof(database)
            ),
        };

    private static StorageTable InboxOf(DbContext database) =>
        database switch
        {
            SalesDbContext => SalesDbContext.Inbox,
            InventoryDbContext => InventoryDbContext.Inbox,
            _ => throw new ArgumentException(
                $"{database.GetType().Name} has no known inbox.",
                nameof(database)
            ),
        };

    // The tables are the modules' own constant identities, never caller input.
    private static string Select(string columns, StorageTable table) =>
        $"SELECT {columns} FROM \"{table.Schema}\".\"{table.Name}\"";
}
