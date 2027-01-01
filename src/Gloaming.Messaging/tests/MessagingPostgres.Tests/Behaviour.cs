using System.Data.Common;
using Gloaming.Messaging.MappingBehaviour;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// The storage behaviour on PostgreSQL in full, through plain Npgsql, as a consumer without EF calls it:
// the caller opens each connection, begins and ends each transaction and creates the tables from the
// package's DDL. Nothing is registered and no DbContext exists.
public sealed class NpgsqlCallerTests(PostgreSqlFixture postgres) : CallerBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlOutboxClaimTests(PostgreSqlFixture postgres)
    : OutboxClaimBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlDispatchOutcomeTests(PostgreSqlFixture postgres)
    : DispatchOutcomeBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlUndoneLeaseTests(PostgreSqlFixture postgres)
    : UndoneLeaseBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);

    protected override string UndoLeaseSql(string outboxTable, string condition) => $"""
        CREATE FUNCTION undo_lease() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            UPDATE {outboxTable} SET lease_token = NULL, lease_until = NULL WHERE message_id = NEW.message_id;
            RETURN NULL;
        END $$;
        CREATE TRIGGER undo_lease AFTER UPDATE ON {outboxTable}
        FOR EACH ROW WHEN ({condition}) EXECUTE FUNCTION undo_lease();
        """;
}

public sealed class NpgsqlOutboxFailureTests(PostgreSqlFixture postgres)
    : OutboxFailureBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

// The clock_timestamp() of this database moves at every call, so a statement that reads it twice
// stores two times.
public sealed class NpgsqlRecordedTimeTests(PostgreSqlFixture postgres)
    : RecordedTimeBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateWithMovingClockAsync(postgres);
}

public sealed class NpgsqlInboxProcessingTests(PostgreSqlFixture postgres)
    : InboxProcessingBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlInboxFailureTests(PostgreSqlFixture postgres)
    : InboxFailureBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlUnreadableRowTests(PostgreSqlFixture postgres)
    : UnreadableRowBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlTransactionTests(PostgreSqlFixture postgres)
    : ServerTransactionBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlDeadLetterTests(PostgreSqlFixture postgres)
    : DeadLetterBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlDeadLetterDiscardTests(PostgreSqlFixture postgres)
    : DeadLetterDiscardBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlRetentionTests(PostgreSqlFixture postgres)
    : RetentionBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlInboxBacklogTests(PostgreSqlFixture postgres)
    : InboxBacklogBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlDueIntentBacklogTests(PostgreSqlFixture postgres)
    : DueIntentBacklogBehaviour<BillingStore>
{
    protected override async Task<DueIntentHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);
}

public sealed class NpgsqlPayloadTests(PostgreSqlFixture postgres) : PayloadBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlIdentityTests(PostgreSqlFixture postgres)
    : IdentityBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

// Competing writers, also through plain Npgsql.
public sealed class NpgsqlOutboxCompetitionTests(PostgreSqlFixture postgres)
    : OutboxCompetitionBehaviour<BillingStore>
{
    protected override async Task<ServerStorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlConcurrentDispatchTests(PostgreSqlFixture postgres)
    : ConcurrentDispatchBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlInboxCompetitionTests(PostgreSqlFixture postgres)
    : InboxCompetitionBehaviour<BillingStore>
{
    protected override async Task<ServerStorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
}

public sealed class NpgsqlCancellationTests(PostgreSqlFixture postgres)
    : ServerCancellationBehaviour<BillingStore>
{
    protected override async Task<ServerStorageHarness<BillingStore>> ServerHarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);

    protected override string LockTableSql(string table) =>
        $"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE";
}

// Nobody opens this harness.
public sealed class NpgsqlDriverCallTests()
    : CancelledDriverCallBehaviour<BillingStore>(
        new NpgsqlHarness<BillingStore>("Host=unopened", new NpgsqlConnection()),
        new CancelledNpgsql()
    )
{
    protected override IReadOnlyDictionary<string, DriverCall[]> Calls { get; } =
        new Dictionary<string, DriverCall[]>
        {
            ["dispatch"] = [DriverCall.Reader, DriverCall.Read, DriverCall.Close],
            ["process"] = [DriverCall.Reader, DriverCall.Read, DriverCall.Close],
            ["enqueue"] = [DriverCall.NonQuery],
            ["receive"] = [DriverCall.Scalar, DriverCall.Reader, DriverCall.Read, DriverCall.Close],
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
        new PostgresWorkflow<BillingStore, SetupWorkspace, WorkspaceState>(
            new("billing", "processes"),
            new PostgresOutbox<BillingStore>(PostgresBilling.Outbox),
            new WorkspaceMethods().Define()
        ).ReadAsync(transaction, new(Guid.NewGuid()), cancellationToken);

    protected override Task VerifyOutboxTableAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) =>
        PostgresMessagingSchema.VerifyOutboxTableAsync(
            connection,
            PostgresBilling.Outbox,
            cancellationToken
        );
}

public sealed class NpgsqlStatementCancellationTests(PostgreSqlFixture postgres)
    : CancelledStatementBehaviour<BillingStore>(Statements)
{
    private static readonly Dictionary<string, int> Statements = new()
    {
        ["enqueue"] = 1,
        ["dispatch"] = 1,
        ["list outbox"] = 1,
        ["get outbox"] = 1,
        ["redrive outbox"] = 1,
        ["discard outbox"] = 1,
        ["backlog"] = 1,
        ["inbox backlog"] = 1,
        ["due-intent backlog"] = 1,
        ["delete completed"] = 1,
        ["receive"] = 1,
        ["receive again"] = 2,
        ["process"] = 1,
        ["list inbox"] = 1,
        ["get inbox"] = 1,
        ["redrive inbox"] = 1,
        ["discard inbox"] = 1,
        ["delete processed"] = 1,
        ["stage"] = 1,
        ["suppress"] = 2,
        ["suppress pending"] = 2,
        ["release"] = 1,
        ["delete closed"] = 1,
        ["register set"] = 2,
        ["complete set"] = 8,
        ["time out set"] = 5,
        ["register recurrence"] = 1,
        ["plan recurrence"] = 3,
        ["stop recurrence"] = 4,
    };

    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);

    protected override async Task<FailingSession> OpenFailingAsync(
        SchedulingHarness<BillingStore> harness
    ) =>
        await FailingNpgsqlSession.OpenAsync(
            ((PostgresBilling.Harness<BillingStore>)harness.Storage).Connection,
            Token
        );
}

// The shared due-intent and contribution-set classes, through plain Npgsql as well.
public sealed class NpgsqlDueIntentTests(PostgreSqlFixture postgres)
    : DueIntentBehaviour<BillingStore>
{
    protected override async Task<DueIntentHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);
}

public sealed class NpgsqlDueIntentCompetitionTests(PostgreSqlFixture postgres)
    : ServerDueIntentCompetitionBehaviour<BillingStore>
{
    protected override async Task<DueIntentHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);
}

public sealed class NpgsqlContributionTests(PostgreSqlFixture postgres)
    : ContributionBehaviour<BillingStore>
{
    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);
}

public sealed class NpgsqlContributionCompetitionTests(PostgreSqlFixture postgres)
    : ServerContributionCompetitionBehaviour<BillingStore>
{
    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);
}

// The recurrence behaviour suite on PostgreSQL through plain Npgsql, as a consumer without EF calls
// it.
public sealed class NpgsqlRecurrenceTests(PostgreSqlFixture postgres)
    : RecurrenceBehaviour<NpgsqlRecurrenceTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    protected override async Task<RecurrenceHarness<Billing>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<Billing>(postgres);
}

public sealed class NpgsqlRecurrenceCompetitionTests(PostgreSqlFixture postgres)
    : ServerRecurrenceCompetitionBehaviour<BillingStore>
{
    protected override async Task<RecurrenceHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);
}

// The second run through an EF context (EfContextHarness). What it is there for: EF begins, commits
// and rolls back each transaction, and the adapter's OpenDispatchConnectionAsync opens each
// dispatch connection. The stores get the same Npgsql objects as in the plain run, so no other case
// runs again.
public sealed class EfContextStorageTests(PostgreSqlFixture postgres)
    : CallerBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync() =>
        await EfContextHarness.CreateAsync(postgres);
}

// Nobody opens these harnesses.
public sealed class ArgumentTests()
    : ArgumentBehaviour<ArgumentTests.Billing>(
        new NpgsqlHarness<Billing>("Host=unopened", new NpgsqlConnection()),
        new UntouchableTransaction()
    )
{
    public sealed class Billing;
}

public sealed class DueIntentArgumentTests()
    : DueIntentArgumentBehaviour<ArgumentTests.Billing>(
        new PostgresScheduling.Harness<ArgumentTests.Billing>(
            new NpgsqlHarness<ArgumentTests.Billing>("Host=unopened", new NpgsqlConnection())
        ),
        new UntouchableTransaction()
    );

public sealed class ContributionArgumentTests()
    : ContributionArgumentBehaviour<ArgumentTests.Billing>(
        new PostgresScheduling.Harness<ArgumentTests.Billing>(
            new NpgsqlHarness<ArgumentTests.Billing>("Host=unopened", new NpgsqlConnection())
        ),
        new UntouchableTransaction()
    );

public sealed class RegistrationTests() : RegistrationBehaviour(new PostgresRegistrations());

// The limit is 63 bytes in UTF-8 and not 63 characters: the longest name has 32 characters and 63
// bytes, the other one 32 characters and 64 bytes.
public sealed class IdentifierLimitTests()
    : IdentifierLimitBehaviour(
        new PostgresRegistrations(),
        PostgresTableVerificationHarness.Ddl,
        new NpgsqlConnection(),
        longest: new string('é', 31) + "a",
        tooLong: new string('é', 32)
    )
{
    private static readonly PostgresOutbox<Billing> Outbox = new(new("billing", "outbox"));
    private static readonly PostgresDueIntents<Billing> DueIntents = new(
        new("billing", "due_intents"),
        new("billing", "outbox")
    );

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override IReadOnlyList<Func<StorageTable, object>> Stores { get; } =
    [
        table => new PostgresOutbox<Billing>(table),
        table => new PostgresOutboxDeadLetters<Billing>(table),
        table => new PostgresOutboxDispatcher<Billing>(
            table,
            new RecordingPublisher(),
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        ),
        table => new PostgresInbox<Billing>(table),
        table => new PostgresInboxDeadLetters<Billing>(table),
        table => new PostgresInboxProcessor<Billing>(table, TimeSpan.Zero),
        table => new PostgresDueIntents<Billing>(table, new("billing", "outbox")),
        table => new PostgresDueIntents<Billing>(new("billing", "due_intents"), table),
        table => new PostgresContributionSets<Billing>(
            table,
            new("billing", "contributions"),
            Outbox,
            DueIntents
        ),
        table => new PostgresContributionSets<Billing>(
            new("billing", "sets"),
            table,
            Outbox,
            DueIntents
        ),
        table => new PostgresRecurringIntents<Billing>(table, DueIntents),
        table => new PostgresOutboxBacklog<Billing>(table),
        table => new PostgresOutboxRetention<Billing>(table),
        table => new PostgresInboxBacklog<Billing>(table),
        table => new PostgresInboxRetention<Billing>(table),
        table => new PostgresDueIntentBacklog<Billing>(table),
        table => new PostgresDueIntentRetention<Billing>(table),
        table => new PostgresWorkflowRetention<Billing>(table),
        table => new PostgresWorkflow<Billing, Order, Order>(table, Outbox, Definition),
    ];

    protected override IReadOnlyList<Func<StorageTable, Task>> Operations { get; } =
    [
        table =>
            PostgresOutboxDiagnostics.ReadBacklogAsync(
                new UntouchableTransaction(),
                table,
                "billing",
                Token
            ),
        table =>
            PostgresInboxDiagnostics.ReadBacklogAsync(new UntouchableTransaction(), table, Token),
        table =>
            PostgresDueIntentDiagnostics.ReadBacklogAsync(
                new UntouchableTransaction(),
                table,
                Token
            ),
        table =>
            PostgresOutboxRetention.DeleteDispatchedBatchAsync(
                new UntouchableTransaction(),
                table,
                "billing",
                DateTimeOffset.UnixEpoch,
                1,
                Token
            ),
        table =>
            PostgresInboxRetention.DeleteProcessedBatchAsync(
                new UntouchableTransaction(),
                table,
                "billing",
                "orders",
                DateTimeOffset.UnixEpoch,
                1,
                Token
            ),
        table =>
            PostgresDueIntentRetention.DeleteClosedBatchAsync(
                new UntouchableTransaction(),
                table,
                "billing",
                DateTimeOffset.UnixEpoch,
                1,
                Token
            ),
        table =>
            PostgresWorkflowRetention.DeleteCompletedBatchAsync(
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

// The suite over registered storage on PostgreSQL.
public sealed class RegisteredStorageTests(PostgreSqlFixture postgres)
    : RegisteredStorageBehaviour(new PostgresRegistrations())
{
    protected override async Task<DbConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(
            await postgres.CreateDatabaseAsync(TestContext.Current.CancellationToken)
        );
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }
}

public sealed class InboxTransactionSourceTests(PostgreSqlFixture postgres)
    : InboxTransactionSourceBehaviour(new PostgreSqlDatabase(postgres));

public sealed class OpenCancellationTests(PostgreSqlFixture postgres)
    : ServerOpenCancellationBehaviour(new PostgreSqlDatabase(postgres))
{
    // Npgsql doesn't end this wait when the token is cancelled, only at the timeout.
    protected override string LocalServer(int port) =>
        $"Host=127.0.0.1;Port={port};Database=unused;Username=unused;Password=unused;Pooling=false;Timeout=1";
}

// What an EF module saves with its delivery and beside its scheduling stores.
public sealed class EfInboxHandlerTests(PostgreSqlFixture postgres)
    : EfInboxHandlerBehaviour(new PostgresWorkflowHarness(postgres));

// The hosted worker over a batch, whose deliveries each have a context of their own.
public sealed class EfInboxWorkerTests(PostgreSqlFixture postgres)
    : EfInboxWorkerBehaviour(new PostgresWorkflowHarness(postgres));

public sealed class EfDueIntentTests(PostgreSqlFixture postgres)
    : EfDueIntentBehaviour(new PostgreSqlDatabase(postgres), Outbox, Intents)
{
    private static readonly StorageTable Outbox = new("operations", "outbox");
    private static readonly StorageTable Intents = new("operations", "due_intents");

    protected override string SchedulingTablesSql =>
        PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
        + PostgresMessagingSchema.CreateDueIntentTableSql(Intents);

    protected override IDueIntents<WorkflowDatabase> DueIntents { get; } =
        new PostgresDueIntents<WorkflowDatabase>(Intents, Outbox);
}

public sealed class EfRecurrenceTests(PostgreSqlFixture postgres)
    : EfRecurrenceBehaviour(new PostgreSqlDatabase(postgres), Outbox, Intents, Recurring)
{
    private static readonly StorageTable Outbox = new("operations", "outbox");
    private static readonly StorageTable Intents = new("operations", "due_intents");
    private static readonly StorageTable Recurring = new("operations", "recurring_intents");

    protected override string SchedulingTablesSql =>
        PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
        + PostgresMessagingSchema.CreateDueIntentTableSql(Intents)
        + PostgresMessagingSchema.CreateRecurringIntentTableSql(Recurring);

    protected override IDueIntents<WorkflowDatabase> DueIntents { get; } =
        new PostgresDueIntents<WorkflowDatabase>(Intents, Outbox);

    protected override IRecurringIntents<WorkflowDatabase> Recurrence { get; } =
        new PostgresRecurringIntents<WorkflowDatabase>(
            Recurring,
            new PostgresDueIntents<WorkflowDatabase>(Intents, Outbox)
        );
}

public sealed class EfRetentionTests(PostgreSqlFixture postgres)
    : EfRetentionBehaviour(new PostgreSqlDatabase(postgres), Outbox, Inbox, Intents)
{
    private static readonly StorageTable Outbox = new("operations", "outbox");
    private static readonly StorageTable Inbox = new("operations", "inbox");
    private static readonly StorageTable Intents = new("operations", "due_intents");

    protected override string SchedulingTablesSql =>
        PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
        + PostgresMessagingSchema.CreateInboxTableSql(Inbox)
        + PostgresMessagingSchema.CreateDueIntentTableSql(Intents);

    protected override void AddStorage<TPublisher>(IServiceCollection services) =>
        services
            .AddPostgresOutbox<WorkflowDatabase>(Outbox)
            .AddPostgresOutboxDispatcher<WorkflowDatabase, TPublisher>(Outbox, new())
            .AddPostgresOutboxRetention<WorkflowDatabase>(Outbox)
            .AddPostgresInbox<WorkflowDatabase>(Inbox)
            .AddPostgresInboxProcessor<WorkflowDatabase>(Inbox, TimeSpan.FromMinutes(1))
            .AddPostgresInboxRetention<WorkflowDatabase>(Inbox)
            .AddPostgresDueIntents<WorkflowDatabase>(Intents, Outbox)
            .AddPostgresDueIntentRetention<WorkflowDatabase>(Intents);
}

public sealed class EfContributionTests(PostgreSqlFixture postgres)
    : EfContributionBehaviour(new PostgreSqlDatabase(postgres), Sets, Contributed, Outbox, Intents)
{
    private static readonly StorageTable Sets = new("operations", "contribution_sets");
    private static readonly StorageTable Contributed = new("operations", "contributions");
    private static readonly StorageTable Outbox = new("operations", "outbox");
    private static readonly StorageTable Intents = new("operations", "due_intents");

    protected override string SchedulingTablesSql =>
        PostgresMessagingSchema.CreateOutboxTableSql(Outbox)
        + PostgresMessagingSchema.CreateDueIntentTableSql(Intents)
        + PostgresMessagingSchema.CreateContributionTablesSql(Sets, Contributed);

    protected override IContributionSets<WorkflowDatabase> Contributions { get; } =
        new PostgresContributionSets<WorkflowDatabase>(
            Sets,
            Contributed,
            new PostgresOutbox<WorkflowDatabase>(Outbox),
            new PostgresDueIntents<WorkflowDatabase>(Intents, Outbox)
        );
}

// The shared workflow classes. PostgresWorkflowTransactionTests and
// PostgresWorkflowCompetitionTests have cases of their own and are in their own files.
public sealed class PostgresWorkflowTurnTests(PostgreSqlFixture postgres)
    : WorkflowTurnBehaviour(new PostgresWorkflowHarness(postgres));

public sealed class PostgresWorkflowRetentionTests(PostgreSqlFixture postgres)
    : WorkflowRetentionBehaviour(new PostgresWorkflowHarness(postgres));

public sealed class PostgresWorkflowInboxTests(PostgreSqlFixture postgres)
    : WorkflowInboxBehaviour(new PostgresWorkflowHarness(postgres));

public sealed class PostgresWorkflowKeyTests(PostgreSqlFixture postgres)
    : WorkflowKeyBehaviour(new PostgresWorkflowHarness(postgres));

public sealed class PostgresWorkflowSerializationTests(PostgreSqlFixture postgres)
    : WorkflowSerializationBehaviour(new PostgresWorkflowHarness(postgres));

public sealed class PostgresWorkflowUnreadableRowTests(PostgreSqlFixture postgres)
    : WorkflowUnreadableRowBehaviour(new PostgresWorkflowHarness(postgres));

public sealed class PostgresWorkflowIsolationTests(PostgreSqlFixture postgres)
    : ServerWorkflowBehaviour(new PostgresWorkflowHarness(postgres));

public sealed class PostgresWorkflowCancellationTests(PostgreSqlFixture postgres)
    : WorkflowCancellationBehaviour(new PostgresWorkflowHarness(postgres));

// A turn reads the row under its lock, writes it and enqueues its request. A reply that finds no row
// waits for the advisory lock of an open start and reads again.
public sealed class PostgresWorkflowStatementTests(PostgreSqlFixture postgres)
    : WorkflowStatementBehaviour(
        new PostgresWorkflowHarness(postgres),
        new Dictionary<string, int>
        {
            ["start"] = 3,
            ["reply"] = 3,
            ["reply to an unknown workflow"] = 3,
            ["read"] = 1,
            ["retention"] = 1,
        }
    )
{
    protected override async Task<FailingSession> OpenFailingAsync(string connection) =>
        await FailingNpgsqlSession.OpenAsync(connection, Token);
}

// The verification of a check or an index out of force, and of a table that another session holds.
public sealed class ServerTableVerificationTests(PostgreSqlFixture postgres)
    : ServerTableVerificationBehaviour
{
    protected override async Task<ServerTableVerificationHarness> HarnessAsync() =>
        await PostgresTableVerificationHarness.CreateAsync(postgres);
}

// The EF mapping of each table against the package's DDL text.
public sealed class MappedTableTests(PostgreSqlFixture postgres)
    : MappedTableBehaviour(new PostgresMappedTableHarness(postgres));
