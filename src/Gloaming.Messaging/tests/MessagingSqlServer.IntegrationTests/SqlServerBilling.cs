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

    public abstract class Harness<TStore> : StorageHarness<TStore>
    {
        private static readonly OutboxDispatchOptions Dispatch = new(
            TimeSpan.FromSeconds(30),
            TimeSpan.Zero
        );

        public override string OutboxTable => "billing.[outbox]]messages]";
        public override string InboxTable => "billing.inbox";
        public override string InvoiceTable => "billing.invoices";

        public override IOutbox<TStore> Outbox { get; } =
            new SqlServerOutbox<TStore>(SqlServerBilling.Outbox);

        public override IInbox<TStore> Inbox { get; } =
            new SqlServerInbox<TStore>(SqlServerBilling.Inbox);

        public override IOutbox<TStore> BudgetedOutbox(int maximumPayloadBytes) =>
            new SqlServerOutbox<TStore>(SqlServerBilling.Outbox, maximumPayloadBytes);

        public override IInbox<TStore> BudgetedInbox(int maximumPayloadBytes) =>
            new SqlServerInbox<TStore>(SqlServerBilling.Inbox, maximumPayloadBytes);

        public override void RegisterOutbox(IServiceCollection services, int maximumPayloadBytes) =>
            services.AddSqlServerOutbox<TStore>(SqlServerBilling.Outbox, maximumPayloadBytes);

        public override void RegisterInbox(IServiceCollection services, int maximumPayloadBytes) =>
            services.AddSqlServerInbox<TStore>(SqlServerBilling.Inbox, maximumPayloadBytes);

        public override IOutboxDeadLetters<TStore> OutboxDeadLetters { get; } =
            new SqlServerOutboxDeadLetters<TStore>(SqlServerBilling.Outbox);

        public override IInboxDeadLetters<TStore> InboxDeadLetters { get; } =
            new SqlServerInboxDeadLetters<TStore>(SqlServerBilling.Inbox);

        public override IOutboxDispatcher<TStore> Dispatcher(
            IMessagePublisher publisher,
            IOutboxFailurePolicy<TStore>? failurePolicy = null
        ) =>
            new SqlServerOutboxDispatcher<TStore>(
                SqlServerBilling.Outbox,
                publisher,
                Dispatch,
                failurePolicy
            );

        public override IInboxProcessor<TStore> Processor(
            Func<string, IInboxFailurePolicy<TStore>?>? failurePolicies = null
        ) =>
            new SqlServerInboxProcessor<TStore>(
                SqlServerBilling.Inbox,
                new(TimeSpan.Zero),
                failurePolicies
            );

        public override async Task ExpireOutboxLeaseAsync(Guid messageId)
        {
            await using var command = Reads.CreateCommand();
            command.CommandText = $"""
                UPDATE {OutboxTable} SET lease_until = DATEADD(second, -1, SYSDATETIMEOFFSET())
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
                await SqlServerOutboxDiagnostics.ReadBacklogAsync(
                    transaction,
                    SqlServerBilling.Outbox,
                    routeKey,
                    TestContext.Current.CancellationToken
                )
            ).Pending;

        public override Task<int> DeleteCompletedAsync(
            DbTransaction transaction,
            string routeKey,
            DateTimeOffset completedBefore
        ) =>
            SqlServerOutboxRetention.DeleteCompletedBatchAsync(
                transaction,
                SqlServerBilling.Outbox,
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
            SqlServerInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                SqlServerBilling.Inbox,
                subscriptionKey,
                producerKey,
                processedBefore,
                10,
                TestContext.Current.CancellationToken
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
