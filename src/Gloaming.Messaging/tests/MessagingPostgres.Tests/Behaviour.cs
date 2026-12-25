using System.Data.Common;
using System.Reflection;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Samples.Messaging.Dapper;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// The storage behaviour suite on PostgreSQL through plain Npgsql, as a consumer without EF calls
// it: the caller opens each connection, begins and ends each transaction and creates the tables
// from the package's DDL. Nothing is registered and no DbContext exists.
// NpgsqlCompetingWriterTests runs the rest of the suite this way, and the DapperSample classes run
// the same suite through the Dapper sample's own code.
public sealed class NpgsqlStorageTests(PostgreSqlFixture postgres)
    : ServerStorageBehaviour<NpgsqlStorageTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    protected override async Task<StorageHarness<Billing>> HarnessAsync() =>
        await NpgsqlHarness<Billing>.CreateAsync(postgres);
}

// Competing writers through plain Npgsql, the way NpgsqlStorageTests runs one session at a time.
public sealed class NpgsqlCompetingWriterTests(PostgreSqlFixture postgres)
    : CompetingWriterBehaviour<NpgsqlStorageTests.Billing>
{
    protected override async Task<
        ServerStorageHarness<NpgsqlStorageTests.Billing>
    > HarnessAsync() => await NpgsqlHarness<NpgsqlStorageTests.Billing>.CreateAsync(postgres);
}

public sealed class NpgsqlCancellationTests(PostgreSqlFixture postgres)
    : ServerCancellationBehaviour<NpgsqlStorageTests.Billing>
{
    protected override async Task<
        ServerStorageHarness<NpgsqlStorageTests.Billing>
    > ServerHarnessAsync() => await NpgsqlHarness<NpgsqlStorageTests.Billing>.CreateAsync(postgres);

    protected override string LockTableSql(string table) =>
        $"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE";
}

// The scheduling behaviour suite on PostgreSQL through plain Npgsql, as a consumer without EF calls
// it.
public sealed class NpgsqlSchedulingTests(PostgreSqlFixture postgres)
    : CompetingSchedulingBehaviour<NpgsqlSchedulingTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    protected override async Task<ServerSchedulingHarness<Billing>> ServerHarnessAsync()
    {
        var (connection, reads) = await NpgsqlHarness<Billing>.CreateDatabaseAsync(
            postgres,
            PostgresScheduling.Ddl
        );
        return new PostgresScheduling.Harness<Billing>(
            new NpgsqlHarness<Billing>(connection, reads)
        );
    }
}

// The recurrence behaviour suite on PostgreSQL through plain Npgsql, as a consumer without EF calls
// it.
public sealed class NpgsqlRecurrenceTests(PostgreSqlFixture postgres)
    : RecurrenceBehaviour<NpgsqlRecurrenceTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    protected override async Task<RecurrenceHarness<Billing>> HarnessAsync()
    {
        var (connection, reads) = await NpgsqlHarness<Billing>.CreateDatabaseAsync(
            postgres,
            PostgresScheduling.Ddl
        );
        return new PostgresScheduling.Harness<Billing>(
            new NpgsqlHarness<Billing>(connection, reads)
        );
    }
}

// The storage behaviour suite on PostgreSQL through an EF context (EfContextHarness).
// EfContextCompetingWriterTests runs the rest of the suite this way, and the plain-Npgsql path runs
// the same suite in NpgsqlStorageTests.
public sealed class EfContextStorageTests(PostgreSqlFixture postgres)
    : ServerStorageBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync() =>
        await EfContextHarness.CreateAsync(postgres);
}

// Competing writers through an EF context, the way EfContextStorageTests runs one session at a time.
public sealed class EfContextCompetingWriterTests(PostgreSqlFixture postgres)
    : CompetingWriterBehaviour<EfContextStorageTests.BillingContext>
{
    protected override async Task<
        ServerStorageHarness<EfContextStorageTests.BillingContext>
    > HarnessAsync() => await EfContextHarness.CreateAsync(postgres);
}

// The storage behaviour suite run through the Dapper sample's own code (DapperSampleHarness). The
// suite's caller opens the connections and begins, commits or rolls back the transactions, as the
// sample's caller would. DapperSampleCompetingWriterTests runs the rest of the suite this way.
public sealed class DapperSampleTests(PostgreSqlFixture postgres)
    : ServerStorageBehaviour<DapperModule>
{
    protected override async Task<StorageHarness<DapperModule>> HarnessAsync() =>
        await DapperSampleHarness.CreateAsync(postgres);
}

// Competing writers through the Dapper sample's own code, the way DapperSampleTests runs one session
// at a time.
public sealed class DapperSampleCompetingWriterTests(PostgreSqlFixture postgres)
    : CompetingWriterBehaviour<DapperModule>
{
    protected override async Task<ServerStorageHarness<DapperModule>> HarnessAsync() =>
        await DapperSampleHarness.CreateAsync(postgres);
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
