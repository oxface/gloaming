using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

// The SQLite part of a scheduling harness: the tables beside SqliteBilling's outbox and the stores
// bound to them.
public static class SqliteScheduling
{
    // Table names with a double quote prove the package's quoting.
    public static StorageTable DueIntents { get; } = new("main", "due\"intents");
    public static StorageTable Sets { get; } = new("main", "contribution\"sets");
    public static StorageTable Contributions { get; } = new("main", "set\"contributions");
    public static StorageTable Generations { get; } = new("main", "recurring\"intents");

    // What the consumer's own migration would run after SqliteBilling's.
    public static string Ddl { get; } = $"""
        {SqliteMessagingSchema.CreateDueIntentTableSql(DueIntents)}
        {SqliteMessagingSchema.CreateContributionTablesSql(Sets, Contributions)}
        {SqliteMessagingSchema.CreateRecurringIntentTableSql(Generations)}
        """;

    // The scheduling tables beside SqliteBilling's.
    internal static async Task<SchedulingHarness<TStore>> CreateAsync<TStore>()
    {
        var harness = new Harness<TStore>(await SqliteCaller.CreateAsync<TStore>());
        await harness.ExecuteAsync(Ddl);
        return harness;
    }

    public sealed class Harness<TStore>(StorageHarness<TStore> storage)
        : SchedulingHarness<TStore>(storage)
    {
        public override string DueIntentTable => "\"main\".\"due\"\"intents\"";
        public override string GenerationTable => "\"main\".\"recurring\"\"intents\"";
        public override string SetTable => "\"main\".\"contribution\"\"sets\"";
        public override string ContributionTable => "\"main\".\"set\"\"contributions\"";

        public override IRecurringIntents<TStore> Recurrence { get; } =
            new SqliteRecurringIntents<TStore>(
                Generations,
                new SqliteDueIntents<TStore>(SqliteScheduling.DueIntents, SqliteBilling.Outbox)
            );

        public override IDueIntents<TStore> DueIntents(int maxPayloadBytes) =>
            new SqliteDueIntents<TStore>(
                SqliteScheduling.DueIntents,
                SqliteBilling.Outbox,
                maxPayloadBytes
            );

        public override Task<int> DeleteClosedAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset closedBefore,
            int batchSize,
            CancellationToken? token = null
        ) =>
            SqliteDueIntentRetention.DeleteClosedBatchAsync(
                transaction,
                SqliteScheduling.DueIntents,
                scopeKey,
                closedBefore,
                batchSize,
                token ?? TestContext.Current.CancellationToken
            );

        public override IContributionSets<TStore> ContributionSets(
            IOutbox<TStore> outbox,
            int maxPayloadBytes,
            int maxExpected
        ) =>
            new SqliteContributionSets<TStore>(
                Sets,
                Contributions,
                outbox,
                DueIntents(maxPayloadBytes),
                maxPayloadBytes,
                maxExpected
            );

        public override void RegisterContributionSets(
            IServiceCollection services,
            StorageTable sets,
            StorageTable contributions,
            int maxExpected
        ) =>
            services.AddSqliteContributionSets<TStore>(
                sets,
                contributions,
                maxExpected: maxExpected
            );

        public override string CreateContributionTablesSql(
            StorageTable sets,
            StorageTable contributions
        ) => SqliteMessagingSchema.CreateContributionTablesSql(sets, contributions);

        // SQLite: outcome only. A waiting writer is inside a driver call, which no query shows, so
        // the shared cases prove what the second operation answers, not that it waited. That it
        // waits is proved by SchedulingDecision_ThatWritesNothingInADeferredTransaction_BlocksAnotherWriter
        // and Planning_InADeferredTransaction_BlocksAnotherWriterBeforeItWrites.
        public override Task WaitUntilBlockedAsync(Task competitor) => Task.CompletedTask;
    }
}
