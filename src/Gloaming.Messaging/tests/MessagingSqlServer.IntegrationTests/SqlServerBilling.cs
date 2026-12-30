using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The SQL Server part of a storage harness: the schema and the stores bound to it. Each path
// (plain SqlClient, EF context) adds how the caller opens connections and transactions. The
// outbox name contains "]", which quoting must double.
public static class SqlServerBilling
{
    public static StorageTable Outbox { get; } = new("billing", "outbox]messages");
    public static StorageTable Inbox { get; } = new("billing", "inbox");

    // What the consumer's own migration would run. CREATE SCHEMA must be alone in its batch.
    public static IReadOnlyList<string> Ddl { get; } =
    [
        "CREATE SCHEMA billing",
        "CREATE TABLE billing.invoices (id uniqueidentifier PRIMARY KEY)",
        SqlServerMessagingSchema.CreateOutboxTableSql(Outbox),
        SqlServerMessagingSchema.CreateInboxTableSql(Inbox),
    ];

    // A fresh database with the Billing tables and an open connection for the suite's reads.
    public static async Task<(string Connection, SqlConnection Reads)> CreateAsync(
        SqlServerFixture sqlServer,
        bool readCommittedSnapshot,
        CancellationToken cancellationToken
    )
    {
        string connection = await sqlServer.CreateDatabaseAsync(
            readCommittedSnapshot,
            cancellationToken
        );
        var reads = new SqlConnection(connection);
        await reads.OpenAsync(cancellationToken);
        foreach (string ddl in Ddl)
        {
            await using var command = new SqlCommand(ddl, reads);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return (connection, reads);
    }

    // The same database reached through plain SqlClient.
    public static async Task<SqlClientHarness<TStore>> SqlClientAsync<TStore>(
        SqlServerFixture sqlServer,
        bool readCommittedSnapshot,
        CancellationToken cancellationToken
    )
    {
        var (connection, reads) = await CreateAsync(
            sqlServer,
            readCommittedSnapshot,
            cancellationToken
        );
        return new(connection, reads);
    }

    public abstract class Harness<TStore>(string connection) : ServerStorageHarness<TStore>
    {
        protected string Connection { get; } = connection;

        public override Task WaitForBlockedSessionAsync() =>
            SqlServerSessions.WaitForBlockedAsync(
                Connection,
                cancellationToken: TestContext.Current.CancellationToken
            );

        // The same for one session, such as an operation's SqlConnection.ServerProcessId.
        public Task WaitForBlockedSessionAsync(int sessionId) =>
            SqlServerSessions.WaitForBlockedAsync(
                Connection,
                sessionId,
                TestContext.Current.CancellationToken
            );

        // A statement conflicted with a constraint. The tables have no foreign key. The inbox and
        // the outbox have check constraints of their own, and this cannot tell those apart from the
        // installed one: the driver names the constraint only in its message.
        public override bool IsRefusedWrite(DbException failure) =>
            failure is SqlException { Number: 547 };

        // 2627: PRIMARY KEY or UNIQUE constraint; 2601: unique index.
        public override bool IsUniqueViolation(DbException failure) =>
            failure is SqlException { Number: 2627 or 2601 };

        public override string OutboxTable => "billing.[outbox]]messages]";
        public override string InboxTable => "billing.inbox";
        public override string InvoiceTable => "billing.invoices";

        public override IOutbox<TStore> Outbox { get; } =
            new SqlServerOutbox<TStore>(SqlServerBilling.Outbox);

        public override IInbox<TStore> Inbox { get; } =
            new SqlServerInbox<TStore>(SqlServerBilling.Inbox);

        public override IOutbox<TStore> BudgetedOutbox(int maxPayloadBytes) =>
            new SqlServerOutbox<TStore>(SqlServerBilling.Outbox, maxPayloadBytes);

        public override IInbox<TStore> BudgetedInbox(int maxPayloadBytes) =>
            new SqlServerInbox<TStore>(SqlServerBilling.Inbox, maxPayloadBytes);

        public override void RegisterOutbox(IServiceCollection services, int maxPayloadBytes) =>
            services.AddSqlServerOutbox<TStore>(SqlServerBilling.Outbox, maxPayloadBytes);

        public override void RegisterInbox(IServiceCollection services, int maxPayloadBytes) =>
            services.AddSqlServerInbox<TStore>(SqlServerBilling.Inbox, maxPayloadBytes);

        protected override void RegisterDeadLetters(IServiceCollection services) =>
            RegisterDeadLetters(services, SqlServerBilling.Outbox, SqlServerBilling.Inbox);

        protected override void RegisterDeadLetters(
            IServiceCollection services,
            StorageTable outbox,
            StorageTable inbox
        )
        {
            services.AddSqlServerOutboxDeadLetters<TStore>(outbox);
            services.AddSqlServerInboxDeadLetters<TStore>(inbox);
        }

        public override async Task<
            IReadOnlyList<(IOutboxDeadLetters<TStore> Outbox, IInboxDeadLetters<TStore> Inbox)>
        > CopyTablesAsync()
        {
            await ExecuteAsync("CREATE SCHEMA archive");
            await CopyRowsAsync(
                SqlServerMessagingSchema.CreateOutboxTableSql(new("archive", "outbox]messages")),
                "archive.[outbox]]messages]",
                OutboxTable
            );
            await CopyRowsAsync(
                SqlServerMessagingSchema.CreateInboxTableSql(new("archive", "inbox")),
                "archive.inbox",
                InboxTable
            );
            await CopyRowsAsync(
                SqlServerMessagingSchema.CreateOutboxTableSql(
                    new("billing", "outbox]messages_archive")
                ),
                "billing.[outbox]]messages_archive]",
                OutboxTable
            );
            await CopyRowsAsync(
                SqlServerMessagingSchema.CreateInboxTableSql(new("billing", "inbox_archive")),
                "billing.inbox_archive",
                InboxTable
            );
            return
            [
                DeadLettersOf(new("archive", "outbox]messages"), new("archive", "inbox")),
                DeadLettersOf(
                    new("billing", "outbox]messages_archive"),
                    new("billing", "inbox_archive")
                ),
            ];
        }

        protected override void RegisterDispatcher(
            IServiceCollection services,
            OutboxDispatchOptions options
        ) =>
            services.AddSqlServerOutboxDispatcher<TStore, IMessagePublisher>(
                SqlServerBilling.Outbox,
                options
            );

        public override IInboxProcessor<TStore> Processor(
            IInboxFailurePolicy<TStore>? failurePolicy = null,
            TimeSpan retryDelay = default
        ) => new SqlServerInboxProcessor<TStore>(SqlServerBilling.Inbox, retryDelay, failurePolicy);

        public override Task<OutboxBacklogSnapshot> BacklogAsync(
            DbTransaction transaction,
            string routeKey,
            CancellationToken? token = null
        ) =>
            SqlServerOutboxDiagnostics.ReadBacklogAsync(
                transaction,
                SqlServerBilling.Outbox,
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
            SqlServerOutboxRetention.DeleteDispatchedBatchAsync(
                transaction,
                SqlServerBilling.Outbox,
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
            SqlServerInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                SqlServerBilling.Inbox,
                subscriptionKey,
                producerKey,
                processedBefore,
                batchSize,
                token ?? TestContext.Current.CancellationToken
            );

        public override async Task<DateTimeOffset> DatabaseNowAsync()
        {
            await using var command = Reads.CreateCommand();
            command.CommandText = "SELECT SYSDATETIMEOFFSET()";
            return (DateTimeOffset)
                (await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        }
    }
}
