using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

// The storage behaviour on SQLite in full, through plain Microsoft.Data.Sqlite, as a consumer without
// EF (or with Dapper, which adds only extension methods on the same connection) calls it: the caller
// opens each connection, begins and ends each transaction and creates the tables from the package's
// DDL. Nothing is registered and no DbContext exists. Caller transactions begin deferred, the hardest
// case: each operation must take the write lock itself. SqliteTransactionTests and
// SqliteCancellationTests have cases of their own and are in their own files.
public sealed class SqliteCallerTests : CallerBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteOutboxClaimTests : OutboxClaimBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

// Here the driver polls for the write lock.
public sealed class SqliteConcurrentDispatchTests : ConcurrentDispatchBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteDispatchOutcomeTests : DispatchOutcomeBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteUndoneLeaseTests : UndoneLeaseBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();

    // SQLite takes no schema name for the table of a trigger.
    protected override string UndoLeaseSql(string outboxTable, string condition)
    {
        string name = outboxTable.Replace("\"main\".", "", StringComparison.Ordinal);
        return $"""
            CREATE TRIGGER undo_lease AFTER UPDATE ON {name} WHEN {condition}
            BEGIN
                UPDATE {name} SET lease_token = NULL, lease_until = NULL WHERE message_id = NEW.message_id;
            END
            """;
    }
}

public sealed class SqliteOutboxFailureTests : OutboxFailureBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteRecordedTimeTests : RecordedTimeBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteInboxFailureTests : InboxFailureBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteInboxProcessingTests : InboxProcessingBehaviour<BillingStore>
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

public sealed class SqliteDeadLetterDiscardTests : DeadLetterDiscardBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteRetentionTests : RetentionBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqliteCaller.CreateAsync<BillingStore>();
}

public sealed class SqliteInboxBacklogTests : InboxBacklogBehaviour<BillingStore>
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

// Caller transactions begin deferred, the hardest case: planning and stopping must take the write
// lock themselves.
public sealed class SqliteRecurrenceCompetitionTests : RecurrenceCompetitionBehaviour<BillingStore>
{
    protected override async Task<RecurrenceHarness<BillingStore>> HarnessAsync() =>
        await SqliteScheduling.CreateAsync<BillingStore>();
}

// Nobody opens these harnesses.
public sealed class ArgumentTests()
    : ArgumentBehaviour<ArgumentTests.Billing>(
        SqliteCaller.Unopened<Billing>(),
        new UntouchableTransaction()
    )
{
    public sealed class Billing;
}

public sealed class DueIntentArgumentTests()
    : DueIntentArgumentBehaviour<ArgumentTests.Billing>(
        new SqliteScheduling.Harness<ArgumentTests.Billing>(
            SqliteCaller.Unopened<ArgumentTests.Billing>()
        ),
        new UntouchableTransaction()
    );

public sealed class ContributionArgumentTests()
    : ContributionArgumentBehaviour<ArgumentTests.Billing>(
        new SqliteScheduling.Harness<ArgumentTests.Billing>(
            SqliteCaller.Unopened<ArgumentTests.Billing>()
        ),
        new UntouchableTransaction()
    );

public sealed class RegistrationTests() : RegistrationBehaviour(new SqliteRegistrations());

// The suite over registered storage on SQLite.
public sealed class RegisteredStorageTests() : RegisteredStorageBehaviour(new SqliteRegistrations())
{
    protected override async Task<DbConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }
}

public sealed class InboxTransactionSourceTests(SqliteFixture sqlite)
    : InboxTransactionSourceBehaviour(new SqliteDatabase(sqlite));

// What an EF module saves with its delivery and beside its scheduling stores.
public sealed class EfInboxHandlerTests(SqliteFixture sqlite)
    : EfInboxHandlerBehaviour(new SqliteWorkflowHarness(sqlite));

// The hosted worker over a batch, whose deliveries each have a context of their own.
public sealed class EfInboxWorkerTests(SqliteFixture sqlite)
    : EfInboxWorkerBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class EfDueIntentTests(SqliteFixture sqlite)
    : EfDueIntentBehaviour(new SqliteDatabase(sqlite), Outbox, Intents)
{
    private static readonly StorageTable Outbox = new("main", "outbox");
    private static readonly StorageTable Intents = new("main", "due_intents");

    protected override string SchedulingTablesSql =>
        SqliteMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqliteMessagingSchema.CreateDueIntentTableSql(Intents);

    protected override IDueIntents<WorkflowDatabase> DueIntents { get; } =
        new SqliteDueIntents<WorkflowDatabase>(Intents, Outbox);
}

public sealed class EfRecurrenceTests(SqliteFixture sqlite)
    : EfRecurrenceBehaviour(new SqliteDatabase(sqlite), Outbox, Intents, Recurring)
{
    private static readonly StorageTable Outbox = new("main", "outbox");
    private static readonly StorageTable Intents = new("main", "due_intents");
    private static readonly StorageTable Recurring = new("main", "recurring_intents");

    protected override string SchedulingTablesSql =>
        SqliteMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqliteMessagingSchema.CreateDueIntentTableSql(Intents)
        + SqliteMessagingSchema.CreateRecurringIntentTableSql(Recurring);

    protected override IDueIntents<WorkflowDatabase> DueIntents { get; } =
        new SqliteDueIntents<WorkflowDatabase>(Intents, Outbox);

    protected override IRecurringIntents<WorkflowDatabase> Recurrence { get; } =
        new SqliteRecurringIntents<WorkflowDatabase>(
            Recurring,
            new SqliteDueIntents<WorkflowDatabase>(Intents, Outbox)
        );
}

public sealed class EfRetentionTests(SqliteFixture sqlite)
    : EfRetentionBehaviour(new SqliteDatabase(sqlite), Outbox, Inbox, Intents)
{
    private static readonly StorageTable Outbox = new("main", "outbox");
    private static readonly StorageTable Inbox = new("main", "inbox");
    private static readonly StorageTable Intents = new("main", "due_intents");

    protected override string SchedulingTablesSql =>
        SqliteMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqliteMessagingSchema.CreateInboxTableSql(Inbox)
        + SqliteMessagingSchema.CreateDueIntentTableSql(Intents);

    protected override void AddStorage<TPublisher>(IServiceCollection services) =>
        services
            .AddSqliteOutbox<WorkflowDatabase>(Outbox)
            .AddSqliteOutboxDispatcher<WorkflowDatabase, TPublisher>(Outbox, new())
            .AddSqliteOutboxRetention<WorkflowDatabase>(Outbox)
            .AddSqliteInbox<WorkflowDatabase>(Inbox)
            .AddSqliteInboxProcessor<WorkflowDatabase>(Inbox, TimeSpan.FromMinutes(1))
            .AddSqliteInboxRetention<WorkflowDatabase>(Inbox)
            .AddSqliteDueIntents<WorkflowDatabase>(Intents, Outbox)
            .AddSqliteDueIntentRetention<WorkflowDatabase>(Intents);
}

public sealed class EfContributionTests(SqliteFixture sqlite)
    : EfContributionBehaviour(new SqliteDatabase(sqlite), Sets, Contributed, Outbox, Intents)
{
    private static readonly StorageTable Sets = new("main", "contribution_sets");
    private static readonly StorageTable Contributed = new("main", "contributions");
    private static readonly StorageTable Outbox = new("main", "outbox");
    private static readonly StorageTable Intents = new("main", "due_intents");

    protected override string SchedulingTablesSql =>
        SqliteMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqliteMessagingSchema.CreateDueIntentTableSql(Intents)
        + SqliteMessagingSchema.CreateContributionTablesSql(Sets, Contributed);

    protected override IContributionSets<WorkflowDatabase> Contributions { get; } =
        new SqliteContributionSets<WorkflowDatabase>(
            Sets,
            Contributed,
            new SqliteOutbox<WorkflowDatabase>(Outbox),
            new SqliteDueIntents<WorkflowDatabase>(Intents, Outbox)
        );
}

// The shared workflow classes. SqliteWorkflowCompetitionTests and SqliteWorkflowCancellationTests
// have cases of their own and are in their own files.
public sealed class SqliteWorkflowTurnTests(SqliteFixture sqlite)
    : WorkflowTurnBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowTransactionTests(SqliteFixture sqlite)
    : WorkflowTransactionBehaviour(new SqliteWorkflowHarness(sqlite));

// A turn takes the lock, reads the row, writes it and enqueues its request.
public sealed class SqliteWorkflowStatementTests(SqliteFixture sqlite)
    : WorkflowStatementBehaviour(
        new SqliteWorkflowHarness(sqlite),
        new Dictionary<string, int>
        {
            ["start"] = 4,
            ["reply"] = 4,
            ["reply to an unknown workflow"] = 2,
            ["read"] = 1,
            ["retention"] = 1,
        }
    )
{
    protected override async Task<FailingSession> OpenFailingAsync(string connection) =>
        await FailingSqliteSession.OpenAsync(connection, Token);
}

public sealed class SqliteWorkflowRetentionTests(SqliteFixture sqlite)
    : WorkflowRetentionBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowInboxTests(SqliteFixture sqlite)
    : WorkflowInboxBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowKeyTests(SqliteFixture sqlite)
    : WorkflowKeyBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowSerializationTests(SqliteFixture sqlite)
    : WorkflowSerializationBehaviour(new SqliteWorkflowHarness(sqlite));

public sealed class SqliteWorkflowUnreadableRowTests(SqliteFixture sqlite)
    : WorkflowUnreadableRowBehaviour(new SqliteWorkflowHarness(sqlite));

// A key with an ON CONFLICT clause of its own drops or replaces a duplicate, or ends the caller's
// transaction. The lowercase word shows that the clause is read in any case.
public sealed class DuplicateKeyVerificationTests : DuplicateKeyVerificationBehaviour
{
    private static readonly string[] Actions = ["REPLACE", "ignore", "ROLLBACK", "FAIL"];

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqliteTableVerificationHarness.CreateAsync();

    protected override IEnumerable<(string Sql, string[] Names)> KeysThatDoNotRefuse(string sql) =>
        from action in Actions
        from key in SqliteTableVerificationHarness.KeysWithConflictClause(sql, action)
        select (key.Sql, new[] { key.Kind, "ON CONFLICT " + action.ToUpperInvariant() });
}
