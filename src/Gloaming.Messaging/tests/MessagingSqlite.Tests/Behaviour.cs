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

// The storage behaviour on SQLite in full, through plain Microsoft.Data.Sqlite, as a consumer without
// EF (or with Dapper, which adds only extension methods on the same connection) calls it: the caller
// opens each connection, begins and ends each transaction and creates the tables from the package's
// DDL. Nothing is registered and no DbContext exists. Caller transactions begin deferred, the hardest
// case: each operation must take the write lock itself. SqliteOutboxClaimTests and
// SqliteTransactionTests have cases of their own and are in their own files.
public sealed class SqliteCallerTests : CallerBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteOutboxFailureTests : OutboxFailureBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteInboxFailureTests : InboxFailureBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteUnreadableRowTests : UnreadableRowBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteDeadLetterTests : DeadLetterBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteRetentionTests : RetentionBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqlitePayloadTests : PayloadBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteIdentityTests : IdentityBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

// The second run through an EF context. What it is there for: EF begins, commits and rolls back each
// transaction, and the adapter's OpenDispatchConnectionAsync opens each dispatch connection. EF begins
// IMMEDIATE, as the driver's BeginTransaction() does, so here the caller holds the write lock before
// the stores run. Only the cases about what the caller brings run again.
public sealed class EfContextStorageTests : CallerBehaviour<EfContextStorageTests.BillingContext>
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
                    nameof(
                        SqliteContributionSetServiceCollectionExtensions.AddSqliteContributionSets
                    ),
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

// The shared workflow classes. SqliteWorkflowCompetitionTests and SqliteWorkflowCancellationTests
// have cases of their own and are in their own files.
public sealed class SqliteWorkflowTurnTests(SqliteFixture sqlite)
    : WorkflowTurnBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowTransactionTests(SqliteFixture sqlite)
    : WorkflowTransactionBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowInboxTests(SqliteFixture sqlite)
    : WorkflowInboxBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowKeyTests(SqliteFixture sqlite)
    : WorkflowKeyBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowSerializationTests(SqliteFixture sqlite)
    : WorkflowSerializationBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowUnreadableRowTests(SqliteFixture sqlite)
    : WorkflowUnreadableRowBehaviour(new SqliteWorkflowHarness(sqlite));
