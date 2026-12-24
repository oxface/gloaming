using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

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

    public abstract class Harness<TStore>(string connection) : ServerStorageHarness<TStore>
    {
        protected string Connection { get; } = connection;

        public override Task WaitForBlockedSessionAsync() =>
            PostgreSqlSessions.WaitForBlockedAsync(
                Connection,
                cancellationToken: TestContext.Current.CancellationToken
            );

        public override bool IsRefusedWrite(DbException failure) =>
            failure
                is PostgresException
                {
                    SqlState: PostgresErrorCodes.CheckViolation,
                    ConstraintName: "refused_writes"
                };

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

        protected override void RegisterDispatcher(
            IServiceCollection services,
            OutboxDispatchOptions options
        ) =>
            services.AddPostgresOutboxDispatcher<TStore, IMessagePublisher>(
                PostgresBilling.Outbox,
                options
            );

        public override IInboxProcessor<TStore> Processor(
            IInboxFailurePolicy<TStore>? failurePolicy = null,
            TimeSpan retryDelay = default
        ) => new PostgresInboxProcessor<TStore>(PostgresBilling.Inbox, retryDelay, failurePolicy);

        public override Task<OutboxBacklogSnapshot> BacklogAsync(
            DbTransaction transaction,
            string routeKey
        ) =>
            PostgresOutboxDiagnostics.ReadBacklogAsync(
                transaction,
                PostgresBilling.Outbox,
                routeKey,
                TestContext.Current.CancellationToken
            );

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
            DateTimeOffset processedBefore,
            CancellationToken? token = null
        ) =>
            PostgresInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                PostgresBilling.Inbox,
                subscriptionKey,
                producerKey,
                processedBefore,
                10,
                token ?? TestContext.Current.CancellationToken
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
