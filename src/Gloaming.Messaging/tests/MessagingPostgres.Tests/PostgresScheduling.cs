using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Postgres.Tests;

// The PostgreSQL part of a scheduling harness: the tables beside PostgresBilling's outbox and the
// stores bound to them.
public static class PostgresScheduling
{
    public static StorageTable DueIntents { get; } = new("billing", "due_intents");
    public static StorageTable Sets { get; } = new("billing", "contribution_sets");
    public static StorageTable Contributions { get; } = new("billing", "contributions");
    public static StorageTable Generations { get; } = new("billing", "recurring_intents");

    // What the consumer's own migration would run.
    public static IReadOnlyList<string> Ddl { get; } =
    [
        .. PostgresBilling.Ddl,
        PostgresMessagingSchema.CreateDueIntentTableSql(DueIntents),
        PostgresMessagingSchema.CreateContributionTablesSql(Sets, Contributions),
        PostgresMessagingSchema.CreateRecurringIntentTableSql(Generations),
    ];

    // A fresh database with these tables.
    internal static async Task<Harness<TStore>> CreateAsync<TStore>(PostgreSqlFixture postgres)
    {
        var (connection, reads) = await NpgsqlHarness<TStore>.CreateDatabaseAsync(postgres, Ddl);
        return new(new NpgsqlHarness<TStore>(connection, reads));
    }

    public sealed class Harness<TStore>(ServerStorageHarness<TStore> storage)
        : SchedulingHarness<TStore>(storage)
    {
        private readonly ServerStorageHarness<TStore> _server = storage;

        public override string DueIntentTable => "billing.due_intents";
        public override string GenerationTable => "billing.recurring_intents";
        public override string SetTable => "billing.contribution_sets";
        public override string ContributionTable => "billing.contributions";

        public override IRecurringIntents<TStore> Recurrence { get; } =
            new PostgresRecurringIntents<TStore>(
                Generations,
                new PostgresDueIntents<TStore>(
                    PostgresScheduling.DueIntents,
                    PostgresBilling.Outbox
                )
            );

        public override IDueIntents<TStore> DueIntents(int maxPayloadBytes) =>
            new PostgresDueIntents<TStore>(
                PostgresScheduling.DueIntents,
                PostgresBilling.Outbox,
                maxPayloadBytes
            );

        public override async Task WaitUntilBlockedAsync(Task competitor)
        {
            await _server.WaitForBlockedSessionAsync();
            Assert.False(competitor.IsCompleted);
        }

        public override Task<int> DeleteClosedAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset closedBefore,
            int batchSize,
            CancellationToken? token = null
        ) =>
            PostgresDueIntentRetention.DeleteClosedBatchAsync(
                transaction,
                PostgresScheduling.DueIntents,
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
            new PostgresContributionSets<TStore>(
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
            services.AddPostgresContributionSets<TStore>(
                sets,
                contributions,
                maxExpected: maxExpected
            );

        public override string CreateContributionTablesSql(
            StorageTable sets,
            StorageTable contributions
        ) => PostgresMessagingSchema.CreateContributionTablesSql(sets, contributions);
    }
}
