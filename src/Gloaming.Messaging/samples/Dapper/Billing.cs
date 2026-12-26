using Gloaming.Messaging;

namespace Gloaming.Samples.Messaging.Dapper;

// The module's tables. The DDL that creates them is the module's own migration
// (BillingMigration), not something Gloaming runs.
public static class Billing
{
    public static StorageTable OutboxTable { get; } = new("billing", "outbox");
    public static StorageTable InboxTable { get; } = new("billing", "inbox");
}
