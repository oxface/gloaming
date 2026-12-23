using System.Data.Common;
using Gloaming.Messaging.Postgres;

namespace Gloaming.Messaging.StorageBehaviour;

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

    public sealed class Harness<TStore>(StorageHarness<TStore> storage)
        : ServerSchedulingHarness<TStore>(storage)
    {
        private readonly PostgresRecurringIntents<TStore> _recurrence = new(
            Generations,
            new PostgresDueIntents<TStore>(PostgresScheduling.DueIntents, PostgresBilling.Outbox)
        );

        public override string DueIntentTable => "billing.due_intents";
        public override string SetTable => "billing.contribution_sets";
        public override string ContributionTable => "billing.contributions";

        public override IDueIntents<TStore> DueIntents(int maximumPayloadBytes) =>
            new PostgresDueIntents<TStore>(
                PostgresScheduling.DueIntents,
                PostgresBilling.Outbox,
                maximumPayloadBytes
            );

        public override Task<int> DeleteClosedAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset closedBefore,
            int batchSize
        ) =>
            PostgresDueIntentRetention.DeleteClosedBatchAsync(
                transaction,
                PostgresScheduling.DueIntents,
                scopeKey,
                closedBefore,
                batchSize,
                TestContext.Current.CancellationToken
            );

        public override IContributionSets<TStore> ContributionSets(
            IOutbox<TStore> outbox,
            int maximumPayloadBytes,
            int maximumExpected
        ) =>
            new PostgresContributionSets<TStore>(
                Sets,
                Contributions,
                outbox,
                DueIntents(maximumPayloadBytes),
                maximumPayloadBytes,
                maximumExpected
            );

        public override Task RegisterGenerationAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            IRecurrenceCalendar calendar,
            MissedOccurrences missed
        ) =>
            _recurrence.RegisterAsync(
                transaction,
                key,
                calendar,
                missed,
                TestContext.Current.CancellationToken
            );

        public override Task<RecurrencePlan> PlanGenerationAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            IRecurrenceCalendar calendar,
            MissedOccurrences missed,
            DateTimeOffset observedAt,
            Func<RecurringOccurrence, OutgoingMessage> envelope
        ) =>
            _recurrence.PlanAsync(
                transaction,
                key,
                calendar,
                missed,
                observedAt,
                100,
                envelope,
                TestContext.Current.CancellationToken
            );

        protected override string BlockedSessionsSql =>
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'";
    }
}
