using System.Data.Common;
using Gloaming.Messaging.Postgres;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// The PostgreSQL part of a storage harness: the schema and the stores bound to it. Each path
// (plain Npgsql, EF context) adds how the caller opens connections and transactions.
public static class PostgresBilling
{
    public static StorageTable Outbox { get; } = new("billing", "outbox");
    public static StorageTable Inbox { get; } = new("billing", "inbox");

    // What the consumer's own migration would run.
    public static IReadOnlyList<string> Ddl { get; } =
    [
        "CREATE SCHEMA billing",
        "CREATE TABLE billing.invoices (id uuid PRIMARY KEY)",
        PostgresMessagingSchema.CreateOutboxTableSql(Outbox),
        PostgresMessagingSchema.CreateInboxTableSql(Inbox),
    ];

    public abstract class Harness<TStore> : StorageHarness<TStore>
    {
        private static readonly OutboxDispatchOptions Dispatch = new(
            TimeSpan.FromSeconds(30),
            TimeSpan.Zero
        );

        public override string OutboxTable => "billing.outbox";
        public override string InboxTable => "billing.inbox";
        public override string InvoiceTable => "billing.invoices";

        public override IOutbox<TStore> Outbox { get; } =
            new PostgresOutbox<TStore>(PostgresBilling.Outbox);

        public override IInbox<TStore> Inbox { get; } =
            new PostgresInbox<TStore>(PostgresBilling.Inbox);

        public override IOutbox<TStore> BudgetedOutbox(int maximumPayloadBytes) =>
            new PostgresOutbox<TStore>(PostgresBilling.Outbox, maximumPayloadBytes);

        public override IInbox<TStore> BudgetedInbox(int maximumPayloadBytes) =>
            new PostgresInbox<TStore>(PostgresBilling.Inbox, maximumPayloadBytes);

        public override void RegisterOutbox(IServiceCollection services, int maximumPayloadBytes) =>
            services.AddPostgresOutbox<TStore>(PostgresBilling.Outbox, maximumPayloadBytes);

        public override void RegisterInbox(IServiceCollection services, int maximumPayloadBytes) =>
            services.AddPostgresInbox<TStore>(PostgresBilling.Inbox, maximumPayloadBytes);

        public override IOutboxDeadLetters<TStore> OutboxDeadLetters { get; } =
            new PostgresOutboxDeadLetters<TStore>(PostgresBilling.Outbox);

        public override IInboxDeadLetters<TStore> InboxDeadLetters { get; } =
            new PostgresInboxDeadLetters<TStore>(PostgresBilling.Inbox);

        public override IOutboxDispatcher<TStore> Dispatcher(
            IMessagePublisher publisher,
            IOutboxFailurePolicy<TStore>? failurePolicy = null
        ) =>
            new PostgresOutboxDispatcher<TStore>(
                PostgresBilling.Outbox,
                publisher,
                Dispatch,
                failurePolicy
            );

        public override IInboxProcessor<TStore> Processor(
            Func<string, IInboxFailurePolicy<TStore>?>? failurePolicies = null
        ) =>
            new PostgresInboxProcessor<TStore>(
                PostgresBilling.Inbox,
                new(TimeSpan.Zero),
                failurePolicies
            );

        public override async Task ExpireOutboxLeaseAsync(Guid messageId)
        {
            await using var command = Reads.CreateCommand();
            command.CommandText = """
                UPDATE billing.outbox SET lease_until = clock_timestamp() - interval '1 second'
                WHERE message_id = @id AND lease_token IS NOT NULL
                """;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "id";
            parameter.Value = messageId;
            command.Parameters.Add(parameter);
            Assert.Equal(
                1,
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)
            );
        }

        public override async Task<long> PendingAsync(DbTransaction transaction, string routeKey) =>
            (
                await PostgresOutboxDiagnostics.ReadBacklogAsync(
                    transaction,
                    PostgresBilling.Outbox,
                    routeKey,
                    TestContext.Current.CancellationToken
                )
            ).Pending;

        public override Task<int> DeleteCompletedAsync(
            DbTransaction transaction,
            string routeKey,
            DateTimeOffset completedBefore
        ) =>
            PostgresOutboxRetention.DeleteCompletedBatchAsync(
                transaction,
                PostgresBilling.Outbox,
                routeKey,
                completedBefore,
                10,
                TestContext.Current.CancellationToken
            );

        public override Task<int> DeleteProcessedAsync(
            DbTransaction transaction,
            string subscriptionKey,
            string producerKey,
            DateTimeOffset processedBefore
        ) =>
            PostgresInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                PostgresBilling.Inbox,
                subscriptionKey,
                producerKey,
                processedBefore,
                10,
                TestContext.Current.CancellationToken
            );

        public override async Task<DateTimeOffset> DatabaseNowAsync()
        {
            await using var command = Reads.CreateCommand();
            command.CommandText = "SELECT clock_timestamp()";
            return new DateTimeOffset(
                (DateTime)
                    (await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!,
                TimeSpan.Zero
            );
        }
    }
}
