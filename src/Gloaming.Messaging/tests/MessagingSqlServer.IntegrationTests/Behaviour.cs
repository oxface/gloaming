using System.Data.Common;
using Gloaming.Messaging.MappingBehaviour;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The storage behaviour on SQL Server in full, through plain SqlClient, as a consumer without EF (or
// with Dapper, which adds only extension methods on the same connection) calls it: the caller opens
// each connection, begins and ends each transaction and creates the tables from the package's DDL.
// Nothing is registered and no DbContext exists.
//
// READ_COMMITTED_SNAPSHOT is on. With it off a plain read waits for another transaction's
// uncommitted write. No proof here meets one, so these do not run again in that mode; the
// competing-writer proofs do (SqlClientLockingRead…Tests). The cost: a plain read added later to a
// path that only these proofs cover is not tried with the snapshot off.
public sealed class SqlClientCallerTests(SqlServerFixture sqlServer) : CallerBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientOutboxClaimTests(SqlServerFixture sqlServer)
    : OutboxClaimBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientDispatchOutcomeTests(SqlServerFixture sqlServer)
    : DispatchOutcomeBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientOutboxFailureTests(SqlServerFixture sqlServer)
    : OutboxFailureBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientInboxProcessingTests(SqlServerFixture sqlServer)
    : InboxProcessingBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientInboxFailureTests(SqlServerFixture sqlServer)
    : InboxFailureBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientRecordedTimeTests(SqlServerFixture sqlServer)
    : RecordedTimeBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientUnreadableRowTests(SqlServerFixture sqlServer)
    : UnreadableRowBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientDeadLetterTests(SqlServerFixture sqlServer)
    : DeadLetterBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientDeadLetterDiscardTests(SqlServerFixture sqlServer)
    : DeadLetterDiscardBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientRetentionTests(SqlServerFixture sqlServer)
    : RetentionBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientDueIntentTests(SqlServerFixture sqlServer)
    : DueIntentBehaviour<BillingStore>
{
    protected override async Task<DueIntentHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer, readCommittedSnapshot: true);
}

public sealed class SqlClientInboxBacklogTests(SqlServerFixture sqlServer)
    : InboxBacklogBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientDueIntentBacklogTests(SqlServerFixture sqlServer)
    : DueIntentBacklogBehaviour<BillingStore>
{
    protected override async Task<DueIntentHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer, readCommittedSnapshot: true);
}

public sealed class SqlClientPayloadTests(SqlServerFixture sqlServer)
    : PayloadBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientIdentityTests(SqlServerFixture sqlServer)
    : IdentityBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientTransactionTests(SqlServerFixture sqlServer)
    : ServerTransactionBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientCancellationTests(SqlServerFixture sqlServer)
    : ServerCancellationBehaviour<BillingStore>
{
    protected override async Task<ServerStorageHarness<BillingStore>> ServerHarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );

    protected override string LockTableSql(string table) =>
        $"ALTER TABLE {table} SET (LOCK_ESCALATION = TABLE)";
}

// Nobody opens this harness. A dispatch and a verification begin their own transaction, after a check
// that the connection has none. On a server the disposal of a reader drops a SqlException, so only
// the other reports come out of it; RowsAfterTheFirstTests has what must not get lost there.
public sealed class SqlClientDriverCallTests()
    : CancelledDriverCallBehaviour<BillingStore>(
        new SqlClientHarness<BillingStore>("Server=unopened", new SqlConnection()),
        new CancelledSqlClient()
    )
{
    protected override IReadOnlyDictionary<string, DriverCall[]> Calls { get; } =
        new Dictionary<string, DriverCall[]>
        {
            ["dispatch"] =
            [
                DriverCall.TransactionCheck,
                DriverCall.Reader,
                DriverCall.Read,
                DriverCall.NextResult,
                DriverCall.ReadNextResult,
                DriverCall.Close,
            ],
            ["process"] = [DriverCall.Reader, DriverCall.Read, DriverCall.Close],
            ["enqueue"] = [DriverCall.NonQuery],
            ["receive"] =
            [
                DriverCall.NonQuery,
                DriverCall.Reader,
                DriverCall.Read,
                DriverCall.Close,
            ],
            ["list"] = [DriverCall.Reader, DriverCall.Read, DriverCall.Close],
            ["get inbox"] = [DriverCall.Reader, DriverCall.Read, DriverCall.Close],
            ["get outbox"] = [DriverCall.Reader, DriverCall.Read, DriverCall.Close],
            ["discard inbox"] = [DriverCall.NonQuery],
            ["discard outbox"] = [DriverCall.NonQuery],
            ["backlog"] = [DriverCall.Reader, DriverCall.Read, DriverCall.Close],
            ["inbox backlog"] = [DriverCall.Reader, DriverCall.Read, DriverCall.Close],
            ["read workflow"] = [DriverCall.Reader, DriverCall.Read, DriverCall.Close],
            ["verify"] =
            [
                DriverCall.TransactionCheck,
                DriverCall.Scalar,
                DriverCall.NonQuery,
                DriverCall.Reader,
                DriverCall.Read,
                DriverCall.NextResult,
                DriverCall.ReadNextResult,
                DriverCall.Close,
            ],
        };

    protected override Task ReadWorkflowAsync(
        DbTransaction transaction,
        CancellationToken cancellationToken
    ) =>
        new SqlServerWorkflow<BillingStore, SetupWorkspace, WorkspaceState>(
            new("billing", "processes"),
            new SqlServerOutbox<BillingStore>(SqlServerBilling.Outbox),
            new WorkspaceMethods().Define()
        ).ReadAsync(transaction, new(Guid.NewGuid()), cancellationToken);

    protected override Task VerifyOutboxTableAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) =>
        SqlServerMessagingSchema.VerifyOutboxTableAsync(
            connection,
            SqlServerBilling.Outbox,
            cancellationToken
        );
}

// Competing writers through plain SqlClient with READ_COMMITTED_SNAPSHOT on: a plain read beside an
// open write returns the last committed row.
public sealed class SqlClientOutboxCompetitionTests(SqlServerFixture sqlServer)
    : OutboxCompetitionBehaviour<BillingStore>
{
    protected override async Task<ServerStorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientConcurrentDispatchTests(SqlServerFixture sqlServer)
    : ConcurrentDispatchBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientInboxCompetitionTests(SqlServerFixture sqlServer)
    : InboxCompetitionBehaviour<BillingStore>
{
    protected override async Task<ServerStorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

public sealed class SqlClientRecurrenceTests(SqlServerFixture sqlServer)
    : RecurrenceBehaviour<BillingStore>
{
    protected override async Task<RecurrenceHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
}

public sealed class SqlClientRecurrenceCompetitionTests(SqlServerFixture sqlServer)
    : ServerRecurrenceCompetitionBehaviour<BillingStore>
{
    protected override async Task<RecurrenceHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
}

public sealed class SqlClientDueIntentCompetitionTests(SqlServerFixture sqlServer)
    : ServerDueIntentCompetitionBehaviour<BillingStore>
{
    protected override async Task<DueIntentHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer, readCommittedSnapshot: true);
}

public sealed class SqlClientContributionTests(SqlServerFixture sqlServer)
    : ContributionBehaviour<BillingStore>
{
    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
}

public sealed class SqlClientContributionCompetitionTests(SqlServerFixture sqlServer)
    : ServerContributionCompetitionBehaviour<BillingStore>
{
    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
}

// Competing writers with READ_COMMITTED_SNAPSHOT off, SQL Server's default for a new database: a
// plain read takes shared locks and waits for another transaction's uncommitted write.
//
// Only these proofs run in this mode: they cover every case in which an operation runs beside
// another transaction's uncommitted write. The cost: a plain read added later to a path that only
// one-session proofs cover is not tried with the snapshot off. EF is not run in this mode either.
// A context opens the connection and begins and ends the transaction, and the same stores send the
// same statements on it.
public sealed class SqlClientLockingReadOutboxTests(SqlServerFixture sqlServer)
    : OutboxCompetitionBehaviour<BillingStore>
{
    protected override async Task<ServerStorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: false,
            Token
        );
}

public sealed class SqlClientLockingReadConcurrentDispatchTests(SqlServerFixture sqlServer)
    : ConcurrentDispatchBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: false,
            Token
        );
}

public sealed class SqlClientLockingReadInboxTests(SqlServerFixture sqlServer)
    : InboxCompetitionBehaviour<BillingStore>
{
    protected override async Task<ServerStorageHarness<BillingStore>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: false,
            Token
        );
}

public sealed class SqlClientLockingReadDueIntentTests(SqlServerFixture sqlServer)
    : ServerDueIntentCompetitionBehaviour<BillingStore>
{
    protected override async Task<DueIntentHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: false
        );
}

public sealed class SqlClientLockingReadRecurrenceTests(SqlServerFixture sqlServer)
    : ServerRecurrenceCompetitionBehaviour<BillingStore>
{
    protected override async Task<RecurrenceHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: false
        );
}

public sealed class SqlClientLockingReadContributionTests(SqlServerFixture sqlServer)
    : ServerContributionCompetitionBehaviour<BillingStore>
{
    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(
            sqlServer,
            readCommittedSnapshot: false
        );
}

// The second run through an EF context (EfContextHarness). What it is there for: EF begins, commits
// and rolls back each transaction, and the adapter's OpenDispatchConnectionAsync opens each
// dispatch connection. The stores get the same SqlClient objects as in the plain run, so no other
// case runs again.
public sealed class EfContextStorageTests(SqlServerFixture sqlServer)
    : CallerBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync() =>
        await EfContextHarness.CreateAsync(sqlServer);
}

// Nobody opens this harness.
public sealed class ArgumentTests()
    : ArgumentBehaviour<ArgumentTests.Billing>(
        new SqlClientHarness<Billing>("Server=unopened", new SqlConnection()),
        new UntouchableTransaction()
    )
{
    public sealed class Billing;
}

public sealed class DueIntentArgumentTests()
    : DueIntentArgumentBehaviour<ArgumentTests.Billing>(
        new SqlServerScheduling.Harness<ArgumentTests.Billing>(
            new SqlClientHarness<ArgumentTests.Billing>("Server=unopened", new SqlConnection())
        ),
        new UntouchableTransaction()
    );

public sealed class ContributionArgumentTests()
    : ContributionArgumentBehaviour<ArgumentTests.Billing>(
        new SqlServerScheduling.Harness<ArgumentTests.Billing>(
            new SqlClientHarness<ArgumentTests.Billing>("Server=unopened", new SqlConnection())
        ),
        new UntouchableTransaction()
    );

public sealed class RegistrationTests() : RegistrationBehaviour(new SqlServerRegistrations());

// The limit is 128 UTF-16 code units.
public sealed class IdentifierLimitTests()
    : IdentifierLimitBehaviour(
        new SqlServerRegistrations(),
        SqlServerTableVerificationHarness.Ddl,
        new SqlConnection(),
        longest: new string('t', 128),
        tooLong: new string('t', 129)
    )
{
    private static readonly SqlServerOutbox<Billing> Outbox = new(new("billing", "outbox"));
    private static readonly SqlServerDueIntents<Billing> DueIntents = new(
        new("billing", "due_intents"),
        new("billing", "outbox")
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override IReadOnlyList<Func<StorageTable, object>> Stores { get; } =
    [
        table => new SqlServerOutbox<Billing>(table),
        table => new SqlServerOutboxDeadLetters<Billing>(table),
        table => new SqlServerOutboxDispatcher<Billing>(
            table,
            new RecordingPublisher(),
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        ),
        table => new SqlServerInbox<Billing>(table),
        table => new SqlServerInboxDeadLetters<Billing>(table),
        table => new SqlServerInboxProcessor<Billing>(table, TimeSpan.Zero),
        table => new SqlServerDueIntents<Billing>(table, new("billing", "outbox")),
        table => new SqlServerDueIntents<Billing>(new("billing", "due_intents"), table),
        table => new SqlServerOutboxBacklog<Billing>(table),
        table => new SqlServerOutboxRetention<Billing>(table),
        table => new SqlServerInboxBacklog<Billing>(table),
        table => new SqlServerInboxRetention<Billing>(table),
        table => new SqlServerDueIntentBacklog<Billing>(table),
        table => new SqlServerDueIntentRetention<Billing>(table),
        table => new SqlServerWorkflowRetention<Billing>(table),
        table => new SqlServerContributionSets<Billing>(
            table,
            new("billing", "contributions"),
            Outbox,
            DueIntents
        ),
        table => new SqlServerContributionSets<Billing>(
            new("billing", "sets"),
            table,
            Outbox,
            DueIntents
        ),
        table => new SqlServerRecurringIntents<Billing>(table, DueIntents),
        table => new SqlServerWorkflow<Billing, Order, Order>(table, Outbox, Definition),
    ];

    protected override IReadOnlyList<Func<StorageTable, Task>> Operations { get; } =
    [
        table =>
            SqlServerOutboxDiagnostics.ReadBacklogAsync(
                new UntouchableTransaction(),
                table,
                "billing",
                Token
            ),
        table =>
            SqlServerInboxDiagnostics.ReadBacklogAsync(new UntouchableTransaction(), table, Token),
        table =>
            SqlServerDueIntentDiagnostics.ReadBacklogAsync(
                new UntouchableTransaction(),
                table,
                Token
            ),
        table =>
            SqlServerOutboxRetention.DeleteDispatchedBatchAsync(
                new UntouchableTransaction(),
                table,
                "billing",
                DateTimeOffset.UnixEpoch,
                1,
                Token
            ),
        table =>
            SqlServerInboxRetention.DeleteProcessedBatchAsync(
                new UntouchableTransaction(),
                table,
                "billing",
                "orders",
                DateTimeOffset.UnixEpoch,
                1,
                Token
            ),
        table =>
            SqlServerDueIntentRetention.DeleteClosedBatchAsync(
                new UntouchableTransaction(),
                table,
                "billing",
                DateTimeOffset.UnixEpoch,
                1,
                Token
            ),
        table =>
            SqlServerWorkflowRetention.DeleteCompletedBatchAsync(
                new UntouchableTransaction(),
                table,
                "order",
                DateTimeOffset.UnixEpoch,
                1,
                Token
            ),
    ];

    private static WorkflowDefinition<Order, Order> Definition { get; } =
        new WorkflowBuilder<Order, Order>("order", 1, new())
            .StartWith(new StartHandler<Order, Order>((_, _) => throw new NotSupportedException()))
            .Build();

    private sealed record Order;
}

// The suite over registered storage on SQL Server.
public sealed class RegisteredStorageTests(SqlServerFixture sqlServer)
    : RegisteredStorageBehaviour(new SqlServerRegistrations())
{
    protected override string BeginSql => "BEGIN TRANSACTION";

    protected override async Task<DbConnection> OpenAsync()
    {
        var connection = new SqlConnection(
            await sqlServer.CreateDatabaseAsync(TestContext.Current.CancellationToken)
        );
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }
}

public sealed class InboxTransactionSourceTests(SqlServerFixture sqlServer)
    : InboxTransactionSourceBehaviour(new SqlServerDatabase(sqlServer));

public sealed class OpenCancellationTests(SqlServerFixture sqlServer)
    : ServerOpenCancellationBehaviour(new SqlServerDatabase(sqlServer))
{
    protected override string LocalServer(int port) =>
        $"Server=127.0.0.1,{port};Database=unused;User Id=unused;Password=unused;Pooling=false";
}

// The mapping of the tables of SqlServerMessagingSchema.
public sealed class MappedTableTests(SqlServerFixture sqlServer)
    : MappedTableBehaviour(new SqlServerMappedTableHarness(sqlServer));

// What an EF module saves with its delivery and beside its scheduling stores.
public sealed class EfInboxHandlerTests(SqlServerFixture sqlServer)
    : EfInboxHandlerBehaviour(new SqlServerWorkflowHarness(sqlServer));

// The hosted worker over a batch, whose deliveries each have a context of their own.
public sealed class EfInboxWorkerTests(SqlServerFixture sqlServer)
    : EfInboxWorkerBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class EfDueIntentTests(SqlServerFixture sqlServer)
    : EfDueIntentBehaviour(new SqlServerDatabase(sqlServer), Outbox, Intents)
{
    private static readonly StorageTable Outbox = new("operations", "outbox");
    private static readonly StorageTable Intents = new("operations", "due_intents");

    protected override string SchedulingTablesSql =>
        SqlServerMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqlServerMessagingSchema.CreateDueIntentTableSql(Intents);

    protected override IDueIntents<WorkflowDatabase> DueIntents { get; } =
        new SqlServerDueIntents<WorkflowDatabase>(Intents, Outbox);
}

public sealed class EfRecurrenceTests(SqlServerFixture sqlServer)
    : EfRecurrenceBehaviour(new SqlServerDatabase(sqlServer), Outbox, Intents, Recurring)
{
    private static readonly StorageTable Outbox = new("operations", "outbox");
    private static readonly StorageTable Intents = new("operations", "due_intents");
    private static readonly StorageTable Recurring = new("operations", "recurring_intents");

    protected override string SchedulingTablesSql =>
        SqlServerMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqlServerMessagingSchema.CreateDueIntentTableSql(Intents)
        + SqlServerMessagingSchema.CreateRecurringIntentTableSql(Recurring);

    protected override IDueIntents<WorkflowDatabase> DueIntents { get; } =
        new SqlServerDueIntents<WorkflowDatabase>(Intents, Outbox);

    protected override IRecurringIntents<WorkflowDatabase> Recurrence { get; } =
        new SqlServerRecurringIntents<WorkflowDatabase>(
            Recurring,
            new SqlServerDueIntents<WorkflowDatabase>(Intents, Outbox)
        );
}

public sealed class EfRetentionTests(SqlServerFixture sqlServer)
    : EfRetentionBehaviour(new SqlServerDatabase(sqlServer), Outbox, Inbox, Intents)
{
    private static readonly StorageTable Outbox = new("operations", "outbox");
    private static readonly StorageTable Inbox = new("operations", "inbox");
    private static readonly StorageTable Intents = new("operations", "due_intents");

    protected override string SchedulingTablesSql =>
        SqlServerMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqlServerMessagingSchema.CreateInboxTableSql(Inbox)
        + SqlServerMessagingSchema.CreateDueIntentTableSql(Intents);

    protected override void AddStorage<TPublisher>(IServiceCollection services) =>
        services
            .AddSqlServerOutbox<WorkflowDatabase>(Outbox)
            .AddSqlServerOutboxDispatcher<WorkflowDatabase, TPublisher>(Outbox, new())
            .AddSqlServerOutboxRetention<WorkflowDatabase>(Outbox)
            .AddSqlServerInbox<WorkflowDatabase>(Inbox)
            .AddSqlServerInboxProcessor<WorkflowDatabase>(Inbox, TimeSpan.FromMinutes(1))
            .AddSqlServerInboxRetention<WorkflowDatabase>(Inbox)
            .AddSqlServerDueIntents<WorkflowDatabase>(Intents, Outbox)
            .AddSqlServerDueIntentRetention<WorkflowDatabase>(Intents);
}

public sealed class EfContributionTests(SqlServerFixture sqlServer)
    : EfContributionBehaviour(new SqlServerDatabase(sqlServer), Sets, Contributed, Outbox, Intents)
{
    private static readonly StorageTable Sets = new("operations", "contribution_sets");
    private static readonly StorageTable Contributed = new("operations", "contributions");
    private static readonly StorageTable Outbox = new("operations", "outbox");
    private static readonly StorageTable Intents = new("operations", "due_intents");

    protected override string SchedulingTablesSql =>
        SqlServerMessagingSchema.CreateOutboxTableSql(Outbox)
        + SqlServerMessagingSchema.CreateDueIntentTableSql(Intents)
        + SqlServerMessagingSchema.CreateContributionTablesSql(Sets, Contributed);

    protected override IContributionSets<WorkflowDatabase> Contributions { get; } =
        new SqlServerContributionSets<WorkflowDatabase>(
            Sets,
            Contributed,
            new SqlServerOutbox<WorkflowDatabase>(Outbox),
            new SqlServerDueIntents<WorkflowDatabase>(Intents, Outbox)
        );
}

// The shared workflow classes. SqlServerWorkflowCompetitionTests and
// SqlServerWorkflowUnreadableRowTests have cases of their own and are in their own files.
public sealed class SqlServerWorkflowTurnTests(SqlServerFixture sqlServer)
    : WorkflowTurnBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowTransactionTests(SqlServerFixture sqlServer)
    : WorkflowTransactionBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowRetentionTests(SqlServerFixture sqlServer)
    : WorkflowRetentionBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowInboxTests(SqlServerFixture sqlServer)
    : WorkflowInboxBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowKeyTests(SqlServerFixture sqlServer)
    : WorkflowKeyBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowSerializationTests(SqlServerFixture sqlServer)
    : WorkflowSerializationBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowIsolationTests(SqlServerFixture sqlServer)
    : ServerWorkflowBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowCancellationTests(SqlServerFixture sqlServer)
    : WorkflowCancellationBehaviour(new SqlServerWorkflowHarness(sqlServer));

// The shared verification of a table's columns. The other verification classes have cases of their
// own and are in their own files.
public sealed class ColumnVerificationTests(SqlServerFixture sqlServer)
    : ColumnVerificationBehaviour
{
    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
}

// The verification of a check or an index out of force, and of a table that another session holds.
public sealed class ServerTableVerificationTests(SqlServerFixture sqlServer)
    : ServerTableVerificationBehaviour
{
    protected override async Task<ServerTableVerificationHarness> HarnessAsync() =>
        await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
}

// With IGNORE_DUP_KEY, SQL Server drops a second row of the same key with a warning, and the store
// takes it for a stored one.
public sealed class DuplicateKeyVerificationTests(SqlServerFixture sqlServer)
    : DuplicateKeyVerificationBehaviour
{
    private const string Option = "IGNORE_DUP_KEY";

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqlServerTableVerificationHarness.CreateAsync(sqlServer);

    protected override IEnumerable<(string Sql, string[] Names)> KeysThatDoNotRefuse(string sql) =>
        sql.Split('\n')
            .Where(line =>
                line.Contains("PRIMARY KEY", StringComparison.Ordinal)
                || line.StartsWith("CREATE UNIQUE", StringComparison.Ordinal)
            )
            .Select(line =>
                (
                    sql.Replace(
                        line,
                        $"{line[..^1]} WITH ({Option} = ON){line[^1]}",
                        StringComparison.Ordinal
                    ),
                    (string[])
                        [
                            line.Contains("PRIMARY KEY", StringComparison.Ordinal)
                                ? "primary key"
                                : "UNIQUE",
                            Option,
                            .. line[(line.LastIndexOf('(') + 1)..line.LastIndexOf(')')].Split(", "),
                        ]
                )
            );
}
