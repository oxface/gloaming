using Gloaming.Messaging.StorageAuthoring;
using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.Sqlite.Tests;

// The generation table beside SqliteBilling's outbox, over the suite's own due-intent table.
internal sealed class SqliteRecurrenceHarness<TStore>(StorageHarness<TStore> storage)
    : RecurrenceHarness<TStore>(storage)
{
    // A table name with a double quote proves the package's quoting.
    private static readonly StorageTable Generations = new("main", "recurring\"intents");

    // What the consumer's own migration would run.
    public static string Ddl { get; } = $"""
        {SqliteMessagingSchema.CreateRecurringIntentTableSql(Generations)}
        {TestDueIntents<TStore>.Ddl}
        """;

    public override string DueIntentTable => TestDueIntents<TStore>.Table;
    public override string GenerationTable => "\"main\".\"recurring\"\"intents\"";

    public override RecurringIntents<TStore> Recurrence { get; } =
        new SqliteRecurringIntents<TStore>(Generations, new TestDueIntents<TStore>());
}
