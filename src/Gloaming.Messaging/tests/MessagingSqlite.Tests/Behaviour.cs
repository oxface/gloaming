using System.Data.Common;
using System.Reflection;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.Sqlite.Tests;

// The suite of SqliteStorageTests with the driver's default BeginTransaction, which is IMMEDIATE:
// the caller holds the write lock from BEGIN, as an EF caller does.
public sealed class SqliteImmediateStorageTests
    : StorageBehaviour<SqliteImmediateStorageTests.Billing>
{
    public sealed class Billing;

    protected override async Task<StorageHarness<Billing>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<Billing>(deferred: false);
}

// The storage behaviour suite on SQLite through an EF context: each transaction is begun and ended
// through EF, which begins IMMEDIATE, and the storage writes on its native transaction; dispatch
// opens the context's closed connection through the EF adapter. The plain-driver path runs the
// same suite in SqliteStorageTests.
public sealed class EfContextStorageTests : StorageBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync()
    {
        string connection = SqliteBilling.NewDatabase();
        var reads = new SqliteConnection(connection);
        await reads.OpenAsync(Token);
        await using (var command = reads.CreateCommand())
        {
            command.CommandText = SqliteBilling.Ddl;
            await command.ExecuteNonQueryAsync(Token);
        }

        return new Harness(connection, reads);
    }

    private sealed class Harness(string connection, SqliteConnection reads)
        : SqliteBilling.Harness<BillingContext>(connection, reads)
    {
        private readonly List<BillingContext> _contexts = [];

        public override async Task<StorageTransaction> BeginAsync() =>
            new ContextTransaction(await Context().Database.BeginTransactionAsync(Token));

        public override Task<DbConnection> DispatchConnectionAsync() =>
            Context().OpenDispatchConnectionAsync(Token);

        public override async ValueTask DisposeAsync()
        {
            foreach (var context in _contexts)
                await context.DisposeAsync();
            await reads.DisposeAsync();
            SqliteBilling.DeleteDatabase(Connection);
        }

        private BillingContext Context()
        {
            var context = new BillingContext(
                new DbContextOptionsBuilder<BillingContext>().UseSqlite(Connection).Options
            );
            _contexts.Add(context);
            return context;
        }
    }

    private sealed class ContextTransaction(IDbContextTransaction transaction) : StorageTransaction
    {
        public override DbTransaction Transaction => transaction.GetDbTransaction();

        public override Task CommitAsync() => transaction.CommitAsync(Token);

        public override Task RollbackAsync() => transaction.RollbackAsync(Token);

        public override ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}

// The suite over registered storage on SQLite.
public sealed class RegisteredStorageTests : RegisteredStorageBehaviour
{
    protected override async Task<RegisteredStorageHarness> HarnessAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return new Harness(connection);
    }

    private sealed class Harness(SqliteConnection connection) : RegisteredStorageHarness
    {
        public override DbConnection Connection => connection;

        public override Assembly Package => typeof(SqliteMessagingSchema).Assembly;

        public override string CreateSql(string prefix) =>
            string.Join(
                '\n',
                SqliteMessagingSchema.CreateOutboxTableSql(Table(prefix, "outbox")),
                SqliteMessagingSchema.CreateInboxTableSql(Table(prefix, "inbox")),
                SqliteMessagingSchema.CreateDueIntentTableSql(Table(prefix, "due")),
                SqliteMessagingSchema.CreateContributionTablesSql(
                    Table(prefix, "sets"),
                    Table(prefix, "contributions")
                ),
                SqliteMessagingSchema.CreateRecurringIntentTableSql(Table(prefix, "recurring")),
                SqliteMessagingSchema.CreateWorkflowTableSql(Table(prefix, "workflows"))
            );

        public override IReadOnlyList<StorageRegistration> Registrations<TStore>(string prefix) =>
            [
                new(
                    nameof(SqliteOutboxServiceCollectionExtensions.AddSqliteOutbox),
                    services => services.AddSqliteOutbox<TStore>(Table(prefix, "outbox")),
                    $"outbox table main.{prefix}_outbox"
                ),
                new(
                    nameof(SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDeadLetters),
                    services =>
                        services.AddSqliteOutboxDeadLetters<TStore>(Table(prefix, "outbox")),
                    $"outbox table main.{prefix}_outbox"
                ),
                new(
                    nameof(SqliteOutboxServiceCollectionExtensions.AddSqliteOutboxDispatcher),
                    services =>
                        services.AddSqliteOutboxDispatcher<TStore, RecordingPublisher>(
                            Table(prefix, "outbox"),
                            Dispatch
                        ),
                    $"outbox table main.{prefix}_outbox"
                ),
                new(
                    nameof(SqliteInboxServiceCollectionExtensions.AddSqliteInbox),
                    services => services.AddSqliteInbox<TStore>(Table(prefix, "inbox")),
                    $"inbox table main.{prefix}_inbox"
                ),
                new(
                    nameof(SqliteInboxServiceCollectionExtensions.AddSqliteInboxDeadLetters),
                    services => services.AddSqliteInboxDeadLetters<TStore>(Table(prefix, "inbox")),
                    $"inbox table main.{prefix}_inbox"
                ),
                new(
                    nameof(SqliteInboxServiceCollectionExtensions.AddSqliteInboxProcessor),
                    services =>
                        services.AddSqliteInboxProcessor<TStore>(
                            Table(prefix, "inbox"),
                            TimeSpan.Zero
                        ),
                    $"inbox table main.{prefix}_inbox"
                ),
                new(
                    nameof(SqliteDueIntentServiceCollectionExtensions.AddSqliteDueIntents),
                    services =>
                        services.AddSqliteDueIntents<TStore>(
                            Table(prefix, "due"),
                            Table(prefix, "outbox")
                        ),
                    $"due-intent table main.{prefix}_due",
                    $"outbox table main.{prefix}_outbox"
                ),
                new(
                    nameof(SqliteDueIntentServiceCollectionExtensions.AddSqliteContributionSets),
                    services =>
                        services.AddSqliteContributionSets<TStore>(
                            Table(prefix, "sets"),
                            Table(prefix, "contributions")
                        ),
                    $"contribution-set table main.{prefix}_sets",
                    $"contribution table main.{prefix}_contributions"
                ),
                new(
                    nameof(SqliteRecurrenceServiceCollectionExtensions.AddSqliteRecurrence),
                    services => services.AddSqliteRecurrence<TStore>(Table(prefix, "recurring")),
                    $"recurring-intent table main.{prefix}_recurring"
                ),
                new(
                    nameof(SqliteWorkflowServiceCollectionExtensions.AddSqliteWorkflow),
                    services =>
                        services.AddSqliteWorkflow<TStore, Start<TStore>, State<TStore>>(
                            Table(prefix, "workflows"),
                            Definition<TStore>()
                        ),
                    $"workflow table main.{prefix}_workflows"
                ),
            ];

        public override ValueTask DisposeAsync() => connection.DisposeAsync();

        private static StorageTable Table(string prefix, string role) =>
            new("main", $"{prefix}_{role}");
    }
}

public sealed class InboxTransactionSourceTests(SqliteFixture sqlite)
    : InboxTransactionSourceBehaviour(new SqliteDatabase(sqlite));
