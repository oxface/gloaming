using System.Data.Common;
using System.Reflection;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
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

public sealed class NpgsqlOutboxFailureTests(PostgreSqlFixture postgres)
    : OutboxFailureBehaviour<BillingStore>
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

public sealed class NpgsqlRetentionTests(PostgreSqlFixture postgres)
    : RetentionBehaviour<BillingStore>
{
    protected override async Task<StorageHarness<BillingStore>> HarnessAsync() =>
        await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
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

// The shared due-intent and contribution-set classes, through plain Npgsql as well.
public sealed class NpgsqlDueIntentTests(PostgreSqlFixture postgres)
    : DueIntentBehaviour<BillingStore>
{
    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);
}

public sealed class NpgsqlContributionTests(PostgreSqlFixture postgres)
    : ContributionBehaviour<BillingStore>
{
    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await PostgresScheduling.CreateAsync<BillingStore>(postgres);
}

public sealed class NpgsqlSchedulingCompetitionTests(PostgreSqlFixture postgres)
    : ServerSchedulingCompetitionBehaviour<BillingStore>
{
    protected override async Task<ServerSchedulingHarness<BillingStore>> ServerHarnessAsync() =>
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

// The second run through an EF context (EfContextHarness). What it is there for: EF begins, commits
// and rolls back each transaction, and the adapter's OpenDispatchConnectionAsync opens each
// dispatch connection. The stores get the same Npgsql objects as in the plain run, so of the
// other cases only those of EfContextOutboxCompetitionTests run again.
public sealed class EfContextStorageTests(PostgreSqlFixture postgres)
    : CallerBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync() =>
        await EfContextHarness.CreateAsync(postgres);
}

// The competing outbox cases through an EF context as well, an exception to the rule for second
// runs. They reach no adapter code that EfContextStorageTests does not, but that class passes with
// an OpenDispatchConnectionAsync that gives several contexts one connection, because its
// dispatchers never use it at the same time. The inbox cases open no dispatch connection, so they
// are left out.
public sealed class EfContextOutboxCompetitionTests(PostgreSqlFixture postgres)
    : OutboxCompetitionBehaviour<EfContextStorageTests.BillingContext>
{
    protected override async Task<
        ServerStorageHarness<EfContextStorageTests.BillingContext>
    > HarnessAsync() => await EfContextHarness.CreateAsync(postgres);
}

// The suite over registered storage on PostgreSQL.
public sealed class RegisteredStorageTests(PostgreSqlFixture postgres) : RegisteredStorageBehaviour
{
    protected override async Task<RegisteredStorageHarness> HarnessAsync()
    {
        var connection = new NpgsqlConnection(
            await postgres.CreateDatabaseAsync(TestContext.Current.CancellationToken)
        );
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return new Harness(connection);
    }

    private sealed class Harness(NpgsqlConnection connection) : RegisteredStorageHarness
    {
        public override DbConnection Connection => connection;

        public override Assembly Package => typeof(PostgresMessagingSchema).Assembly;

        public override string CreateSql(string prefix) =>
            string.Join(
                '\n',
                PostgresMessagingSchema.CreateOutboxTableSql(Table(prefix, "outbox")),
                PostgresMessagingSchema.CreateInboxTableSql(Table(prefix, "inbox")),
                PostgresMessagingSchema.CreateDueIntentTableSql(Table(prefix, "due")),
                PostgresMessagingSchema.CreateContributionTablesSql(
                    Table(prefix, "sets"),
                    Table(prefix, "contributions")
                ),
                PostgresMessagingSchema.CreateRecurringIntentTableSql(Table(prefix, "recurring")),
                PostgresMessagingSchema.CreateWorkflowTableSql(Table(prefix, "workflows"))
            );

        public override IReadOnlyList<StorageRegistration> Registrations<TStore>(string prefix) =>
            [
                new(
                    nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutbox),
                    services => services.AddPostgresOutbox<TStore>(Table(prefix, "outbox")),
                    $"outbox table public.{prefix}_outbox"
                ),
                new(
                    nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxDeadLetters),
                    services =>
                        services.AddPostgresOutboxDeadLetters<TStore>(Table(prefix, "outbox")),
                    $"outbox table public.{prefix}_outbox"
                ),
                new(
                    nameof(PostgresOutboxServiceCollectionExtensions.AddPostgresOutboxDispatcher),
                    services =>
                        services.AddPostgresOutboxDispatcher<TStore, RecordingPublisher>(
                            Table(prefix, "outbox"),
                            Dispatch
                        ),
                    $"outbox table public.{prefix}_outbox"
                ),
                new(
                    nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInbox),
                    services => services.AddPostgresInbox<TStore>(Table(prefix, "inbox")),
                    $"inbox table public.{prefix}_inbox"
                ),
                new(
                    nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInboxDeadLetters),
                    services =>
                        services.AddPostgresInboxDeadLetters<TStore>(Table(prefix, "inbox")),
                    $"inbox table public.{prefix}_inbox"
                ),
                new(
                    nameof(PostgresInboxServiceCollectionExtensions.AddPostgresInboxProcessor),
                    services =>
                        services.AddPostgresInboxProcessor<TStore>(
                            Table(prefix, "inbox"),
                            TimeSpan.Zero
                        ),
                    $"inbox table public.{prefix}_inbox"
                ),
                new(
                    nameof(PostgresDueIntentServiceCollectionExtensions.AddPostgresDueIntents),
                    services =>
                        services.AddPostgresDueIntents<TStore>(
                            Table(prefix, "due"),
                            Table(prefix, "outbox")
                        ),
                    $"due-intent table public.{prefix}_due",
                    $"outbox table public.{prefix}_outbox"
                ),
                new(
                    nameof(
                        PostgresDueIntentServiceCollectionExtensions.AddPostgresContributionSets
                    ),
                    services =>
                        services.AddPostgresContributionSets<TStore>(
                            Table(prefix, "sets"),
                            Table(prefix, "contributions")
                        ),
                    $"contribution-set table public.{prefix}_sets",
                    $"contribution table public.{prefix}_contributions"
                ),
                new(
                    nameof(PostgresRecurrenceServiceCollectionExtensions.AddPostgresRecurrence),
                    services => services.AddPostgresRecurrence<TStore>(Table(prefix, "recurring")),
                    $"recurring-intent table public.{prefix}_recurring"
                ),
                new(
                    nameof(PostgresWorkflowServiceCollectionExtensions.AddPostgresWorkflow),
                    services =>
                        services.AddPostgresWorkflow<TStore, Start<TStore>, State<TStore>>(
                            Table(prefix, "workflows"),
                            Definition<TStore>()
                        ),
                    $"workflow table public.{prefix}_workflows"
                ),
            ];

        public override ValueTask DisposeAsync() => connection.DisposeAsync();

        private static StorageTable Table(string prefix, string role) =>
            new("public", $"{prefix}_{role}");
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

// The shared workflow classes. PostgresWorkflowTransactionTests and
// PostgresWorkflowCompetitionTests have cases of their own and are in their own files.
public sealed class PostgresWorkflowTurnTests(PostgreSqlFixture postgres)
    : WorkflowTurnBehaviour(new PostgresWorkflowHarness(postgres));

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
    : ServerWorkflowCancellationBehaviour(new PostgresWorkflowHarness(postgres));
