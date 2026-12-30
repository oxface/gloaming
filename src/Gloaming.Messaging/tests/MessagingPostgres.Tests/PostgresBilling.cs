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
        public string Connection { get; } = connection;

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

        public override bool IsUniqueViolation(DbException failure) =>
            failure is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

        public override string OutboxTable => "billing.outbox";
        public override string InboxTable => "billing.inbox";
        public override string InvoiceTable => "billing.invoices";

        public override IOutbox<TStore> Outbox { get; } =
            new PostgresOutbox<TStore>(PostgresBilling.Outbox);

        public override IInbox<TStore> Inbox { get; } =
            new PostgresInbox<TStore>(PostgresBilling.Inbox);

        public override IOutbox<TStore> BudgetedOutbox(int maxPayloadBytes) =>
            new PostgresOutbox<TStore>(PostgresBilling.Outbox, maxPayloadBytes);

        public override IInbox<TStore> BudgetedInbox(int maxPayloadBytes) =>
            new PostgresInbox<TStore>(PostgresBilling.Inbox, maxPayloadBytes);

        public override void RegisterOutbox(IServiceCollection services, int maxPayloadBytes) =>
            services.AddPostgresOutbox<TStore>(PostgresBilling.Outbox, maxPayloadBytes);

        public override void RegisterInbox(IServiceCollection services, int maxPayloadBytes) =>
            services.AddPostgresInbox<TStore>(PostgresBilling.Inbox, maxPayloadBytes);

        protected override void RegisterDeadLetters(IServiceCollection services) =>
            RegisterDeadLetters(services, PostgresBilling.Outbox, PostgresBilling.Inbox);

        protected override void RegisterDeadLetters(
            IServiceCollection services,
            StorageTable outbox,
            StorageTable inbox
        )
        {
            services.AddPostgresOutboxDeadLetters<TStore>(outbox);
            services.AddPostgresInboxDeadLetters<TStore>(inbox);
        }

        public override async Task<
            IReadOnlyList<(IOutboxDeadLetters<TStore> Outbox, IInboxDeadLetters<TStore> Inbox)>
        > CopyTablesAsync()
        {
            await ExecuteAsync("CREATE SCHEMA archive");
            await CopyRowsAsync(
                PostgresMessagingSchema.CreateOutboxTableSql(new("archive", "outbox")),
                "archive.outbox",
                OutboxTable
            );
            await CopyRowsAsync(
                PostgresMessagingSchema.CreateInboxTableSql(new("archive", "inbox")),
                "archive.inbox",
                InboxTable
            );
            await CopyRowsAsync(
                PostgresMessagingSchema.CreateOutboxTableSql(new("billing", "outbox_archive")),
                "billing.outbox_archive",
                OutboxTable
            );
            await CopyRowsAsync(
                PostgresMessagingSchema.CreateInboxTableSql(new("billing", "inbox_archive")),
                "billing.inbox_archive",
                InboxTable
            );
            return
            [
                DeadLettersOf(new("archive", "outbox"), new("archive", "inbox")),
                DeadLettersOf(new("billing", "outbox_archive"), new("billing", "inbox_archive")),
            ];
        }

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
            string routeKey,
            CancellationToken? token = null
        ) =>
            PostgresOutboxDiagnostics.ReadBacklogAsync(
                transaction,
                PostgresBilling.Outbox,
                routeKey,
                token ?? TestContext.Current.CancellationToken
            );

        public override Task<int> DeleteCompletedAsync(
            DbTransaction transaction,
            string routeKey,
            DateTimeOffset completedBefore,
            int batchSize = 10,
            CancellationToken? token = null
        ) =>
            PostgresOutboxRetention.DeleteDispatchedBatchAsync(
                transaction,
                PostgresBilling.Outbox,
                routeKey,
                completedBefore,
                batchSize,
                token ?? TestContext.Current.CancellationToken
            );

        public override Task<int> DeleteProcessedAsync(
            DbTransaction transaction,
            string subscriptionKey,
            string producerKey,
            DateTimeOffset processedBefore,
            CancellationToken? token = null,
            int batchSize = 10
        ) =>
            PostgresInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                PostgresBilling.Inbox,
                subscriptionKey,
                producerKey,
                processedBefore,
                batchSize,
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
