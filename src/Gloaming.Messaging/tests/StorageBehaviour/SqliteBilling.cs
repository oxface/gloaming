using System.Data.Common;
using Gloaming.Messaging.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// The SQLite part of a storage harness: one database file per proof, the schema and the stores
// bound to it. Each path (plain Microsoft.Data.Sqlite, EF context) adds how the caller opens
// connections and transactions.
public static class SqliteBilling
{
    // A table name with a double quote proves the package's quoting.
    public static StorageTable Outbox { get; } = new("main", "billing\"outbox");
    public static StorageTable Inbox { get; } = new("main", "billing_inbox");

    // What the consumer's own migration would run; WAL is the consumer's setting.
    public static string Ddl { get; } = $"""
        PRAGMA journal_mode = WAL;
        CREATE TABLE "invoices" (id TEXT PRIMARY KEY) STRICT;
        {SqliteMessagingSchema.CreateOutboxTableSql(Outbox)}
        {SqliteMessagingSchema.CreateInboxTableSql(Inbox)}
        """;

    // A new database file in the temporary directory; pooling is off so disposal releases it.
    public static string NewDatabase() =>
        new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(
                Path.GetTempPath(),
                $"gloaming-messaging-{Guid.NewGuid():N}.db"
            ),
            Pooling = false,
        }.ConnectionString;

    // After every connection to it is closed.
    public static void DeleteDatabase(string connection)
    {
        string path = new SqliteConnectionStringBuilder(connection).DataSource;
        foreach (string suffix in (string[])["", "-wal", "-shm"])
            File.Delete(path + suffix);
    }

    public abstract class Harness<TStore>(string connection, DbConnection reads)
        : StorageHarness<TStore>
    {
        private static readonly OutboxDispatchOptions Dispatch = new(
            TimeSpan.FromSeconds(30),
            TimeSpan.Zero
        );

        protected string Connection { get; } = connection;

        public override DbConnection Reads => reads;

        public override string OutboxTable => "\"main\".\"billing\"\"outbox\"";
        public override string InboxTable => "\"main\".\"billing_inbox\"";
        public override string InvoiceTable => "\"invoices\"";

        // SQLite has one database writer: a second write transaction waits for the first.
        public override bool ConcurrentWriters => false;

        public override IOutbox<TStore> Outbox { get; } =
            new SqliteOutbox<TStore>(SqliteBilling.Outbox);

        public override IInbox<TStore> Inbox { get; } =
            new SqliteInbox<TStore>(SqliteBilling.Inbox);

        public override IOutbox<TStore> BudgetedOutbox(int maximumPayloadBytes) =>
            new SqliteOutbox<TStore>(SqliteBilling.Outbox, maximumPayloadBytes);

        public override IInbox<TStore> BudgetedInbox(int maximumPayloadBytes) =>
            new SqliteInbox<TStore>(SqliteBilling.Inbox, maximumPayloadBytes);

        public override void RegisterOutbox(IServiceCollection services, int maximumPayloadBytes) =>
            services.AddSqliteOutbox<TStore>(SqliteBilling.Outbox, maximumPayloadBytes);

        public override void RegisterInbox(IServiceCollection services, int maximumPayloadBytes) =>
            services.AddSqliteInbox<TStore>(SqliteBilling.Inbox, maximumPayloadBytes);

        public override IOutboxDeadLetters<TStore> OutboxDeadLetters { get; } =
            new SqliteOutboxDeadLetters<TStore>(SqliteBilling.Outbox);

        public override IInboxDeadLetters<TStore> InboxDeadLetters { get; } =
            new SqliteInboxDeadLetters<TStore>(SqliteBilling.Inbox);

        public override IOutboxDispatcher<TStore> Dispatcher(
            IMessagePublisher publisher,
            IOutboxFailurePolicy<TStore>? failurePolicy = null
        ) =>
            new SqliteOutboxDispatcher<TStore>(
                SqliteBilling.Outbox,
                publisher,
                Dispatch,
                failurePolicy
            );

        public override IInboxProcessor<TStore> Processor(
            Func<string, IInboxFailurePolicy<TStore>?>? failurePolicies = null
        ) =>
            new SqliteInboxProcessor<TStore>(
                SqliteBilling.Inbox,
                new(TimeSpan.Zero),
                failurePolicies
            );

        public override async Task ExpireOutboxLeaseAsync(Guid messageId)
        {
            await using var command = Reads.CreateCommand();
            command.CommandText = $"""
                UPDATE {OutboxTable}
                SET lease_until = CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER) - 1000
                WHERE message_id = @id AND lease_token IS NOT NULL
                """;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "id";
            parameter.Value = messageId.ToString("D");
            command.Parameters.Add(parameter);
            Assert.Equal(
                1,
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)
            );
        }

        public override async Task<long> PendingAsync(DbTransaction transaction, string routeKey) =>
            (
                await SqliteOutboxDiagnostics.ReadBacklogAsync(
                    transaction,
                    SqliteBilling.Outbox,
                    routeKey,
                    TestContext.Current.CancellationToken
                )
            ).Pending;

        public override Task<int> DeleteCompletedAsync(
            DbTransaction transaction,
            string routeKey,
            DateTimeOffset completedBefore
        ) =>
            SqliteOutboxRetention.DeleteCompletedBatchAsync(
                transaction,
                SqliteBilling.Outbox,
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
            SqliteInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                SqliteBilling.Inbox,
                subscriptionKey,
                producerKey,
                processedBefore,
                10,
                TestContext.Current.CancellationToken
            );

        // The clock has whole milliseconds, so a row completed just before this call can share
        // the current one. Wait for the next millisecond: every earlier write is then strictly
        // before the returned time, as it is on PostgreSQL's microsecond clock.
        public override async Task<DateTimeOffset> DatabaseNowAsync()
        {
            long first = await MillisecondsAsync();
            long now;
            do now = await MillisecondsAsync();
            while (now <= first);

            return DateTimeOffset.FromUnixTimeMilliseconds(now);
        }

        private async Task<long> MillisecondsAsync()
        {
            await using var command = Reads.CreateCommand();
            command.CommandText =
                "SELECT CAST(ROUND((julianday('now') - 2440587.5) * 86400000.0) AS INTEGER)";
            return (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        }
    }
}
