using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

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

    // A new database file in the temporary directory; pooling is off so disposal releases it. The
    // driver polls for the write lock and has no queue, so of several dispatchers one can empty the
    // backlog while the others wait for all of it. Every commit waits for the disk: on a loaded
    // machine 200 messages took longer than the driver's default of 30 seconds, and the waiting
    // dispatchers failed with "database is locked".
    public static string NewDatabase() =>
        new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(
                Path.GetTempPath(),
                $"gloaming-messaging-{Guid.NewGuid():N}.db"
            ),
            Pooling = false,
            DefaultTimeout = 120,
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
        // The second database of a copy of the tables. A SQLite schema is a database that each
        // connection attaches for itself.
        private string? _archive;

        public string Connection { get; } = connection;

        public override DbConnection Reads => reads;

        public override string OutboxTable => "\"main\".\"billing\"\"outbox\"";
        public override string InboxTable => "\"main\".\"billing_inbox\"";
        public override string InvoiceTable => "\"invoices\"";

        // Ids are stored as lowercase text and times as Unix milliseconds.
        protected override object Stored(Guid id) => id.ToString("D");

        protected override object Stored(DateTimeOffset time) => time.ToUnixTimeMilliseconds();

        // A trigger refuses what a check added to the table would. The table name in a trigger
        // takes no schema.
        public override Task RefuseWritesUnlessAsync(string table, string condition)
        {
            string name = table.Replace("\"main\".", "", StringComparison.Ordinal);
            return ExecuteAsync(
                $"""
                CREATE TRIGGER refused_writes AFTER UPDATE ON {name}
                BEGIN
                    SELECT RAISE(ABORT, 'refused_writes')
                    WHERE EXISTS (SELECT 1 FROM {name} WHERE NOT ({condition}));
                END
                """
            );
        }

        public override Task AllowWritesAsync(string table) =>
            ExecuteAsync("DROP TRIGGER refused_writes");

        // SQLITE_CONSTRAINT_TRIGGER.
        public override bool IsRefusedWrite(DbException failure) =>
            failure is SqliteException { SqliteExtendedErrorCode: 1811 };

        // SQLITE_CONSTRAINT_PRIMARYKEY (1555) and SQLITE_CONSTRAINT_UNIQUE (2067).
        public override bool IsUniqueViolation(DbException failure) =>
            failure is SqliteException { SqliteExtendedErrorCode: 1555 or 2067 };

        // SQLite itself refuses the second BEGIN.
        public override Type TextualTransactionRefusal => typeof(SqliteException);

        public override IOutbox<TStore> Outbox { get; } =
            new SqliteOutbox<TStore>(SqliteBilling.Outbox);

        public override IInbox<TStore> Inbox { get; } =
            new SqliteInbox<TStore>(SqliteBilling.Inbox);

        public override IOutbox<TStore> BudgetedOutbox(int maxPayloadBytes) =>
            new SqliteOutbox<TStore>(SqliteBilling.Outbox, maxPayloadBytes);

        public override IInbox<TStore> BudgetedInbox(int maxPayloadBytes) =>
            new SqliteInbox<TStore>(SqliteBilling.Inbox, maxPayloadBytes);

        public override void RegisterOutbox(IServiceCollection services, int maxPayloadBytes) =>
            services.AddSqliteOutbox<TStore>(SqliteBilling.Outbox, maxPayloadBytes);

        public override void RegisterInbox(IServiceCollection services, int maxPayloadBytes) =>
            services.AddSqliteInbox<TStore>(SqliteBilling.Inbox, maxPayloadBytes);

        protected override void RegisterDeadLetters(IServiceCollection services) =>
            RegisterDeadLetters(services, SqliteBilling.Outbox, SqliteBilling.Inbox);

        protected override void RegisterDeadLetters(
            IServiceCollection services,
            StorageTable outbox,
            StorageTable inbox
        )
        {
            services.AddSqliteOutboxDeadLetters<TStore>(outbox);
            services.AddSqliteInboxDeadLetters<TStore>(inbox);
        }

        public override async Task<
            IReadOnlyList<(IOutboxDeadLetters<TStore> Outbox, IInboxDeadLetters<TStore> Inbox)>
        > CopyTablesAsync()
        {
            _archive = NewDatabase();
            await AttachAsync(Reads);
            await CopyRowsAsync(
                SqliteMessagingSchema.CreateOutboxTableSql(new("archive", "billing\"outbox")),
                "\"archive\".\"billing\"\"outbox\"",
                OutboxTable
            );
            await CopyRowsAsync(
                SqliteMessagingSchema.CreateInboxTableSql(new("archive", "billing_inbox")),
                "\"archive\".\"billing_inbox\"",
                InboxTable
            );
            await CopyRowsAsync(
                SqliteMessagingSchema.CreateOutboxTableSql(new("main", "billing\"outbox_archive")),
                "\"main\".\"billing\"\"outbox_archive\"",
                OutboxTable
            );
            await CopyRowsAsync(
                SqliteMessagingSchema.CreateInboxTableSql(new("main", "billing_inbox_archive")),
                "\"main\".\"billing_inbox_archive\"",
                InboxTable
            );
            return
            [
                DeadLettersOf(new("archive", "billing\"outbox"), new("archive", "billing_inbox")),
                DeadLettersOf(
                    new("main", "billing\"outbox_archive"),
                    new("main", "billing_inbox_archive")
                ),
            ];
        }

        // For each connection that reads the tables; without a copy it has nothing to attach.
        protected async Task AttachAsync(DbConnection connection)
        {
            if (_archive is null)
                return;

            await using var command = connection.CreateCommand();
            command.CommandText = "ATTACH DATABASE @path AS archive";
            var path = command.CreateParameter();
            path.ParameterName = "@path";
            path.Value = new SqliteConnectionStringBuilder(_archive).DataSource;
            command.Parameters.Add(path);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        // After every connection is closed.
        protected void DeleteDatabases()
        {
            DeleteDatabase(Connection);
            if (_archive is not null)
                DeleteDatabase(_archive);
        }

        protected override void RegisterDispatcher(
            IServiceCollection services,
            OutboxDispatchOptions options
        ) =>
            services.AddSqliteOutboxDispatcher<TStore, IMessagePublisher>(
                SqliteBilling.Outbox,
                options
            );

        public override IInboxProcessor<TStore> Processor(
            IInboxFailurePolicy<TStore>? failurePolicy = null,
            TimeSpan retryDelay = default
        ) => new SqliteInboxProcessor<TStore>(SqliteBilling.Inbox, retryDelay, failurePolicy);

        public override Task<OutboxBacklogSnapshot> BacklogAsync(
            DbTransaction transaction,
            string routeKey,
            CancellationToken? token = null
        ) =>
            SqliteOutboxDiagnostics.ReadBacklogAsync(
                transaction,
                SqliteBilling.Outbox,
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
            SqliteOutboxRetention.DeleteDispatchedBatchAsync(
                transaction,
                SqliteBilling.Outbox,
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
            SqliteInboxRetention.DeleteProcessedBatchAsync(
                transaction,
                SqliteBilling.Inbox,
                subscriptionKey,
                producerKey,
                processedBefore,
                batchSize,
                token ?? TestContext.Current.CancellationToken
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
