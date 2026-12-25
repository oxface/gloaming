using System.Data.Common;
using System.Reflection;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The storage behaviour suite on SQL Server through plain SqlClient, as a consumer without EF (or
// with Dapper, which adds only extension methods on the same connection) calls it: the caller
// opens each connection, begins and ends each transaction and creates the tables from the
// package's DDL. Nothing is registered and no DbContext exists. SqlClientCompetingWriterTests runs
// the rest of the suite this way.
//
// READ_COMMITTED_SNAPSHOT is on. With it off a plain read waits for another transaction's
// uncommitted write. No proof here meets one, so these do not run again in that mode; the
// competing-writer proofs do (SqlClientLockingReadTests). The cost: a plain read added later to a
// path that only these proofs cover is not tried with the snapshot off.
public sealed class SqlClientStorageTests(SqlServerFixture sqlServer)
    : ServerStorageBehaviour<SqlClientStorageTests.Billing>
{
    // The store key: a plain type, since no context exists.
    public sealed class Billing;

    // The driver clears the connection of a committed transaction, so the operation refuses it by
    // name. Npgsql keeps that connection and refuses the transaction itself.
    [Fact]
    public async Task StorageOperations_AfterTheirTransactionEnded_AreRefusedByName()
    {
        await using var harness = await HarnessAsync();
        await using var ended = await harness.BeginAsync();
        await ended.CommitAsync();

        await AssertRefusedByNameAsync(harness, ended.Transaction);
    }

    protected override async Task<StorageHarness<Billing>> HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<Billing>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

// Competing writers through plain SqlClient with READ_COMMITTED_SNAPSHOT on: a plain read beside an
// open write returns the last committed row.
public sealed class SqlClientCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterBehaviour<SqlClientStorageTests.Billing>
{
    protected override async Task<
        ServerStorageHarness<SqlClientStorageTests.Billing>
    > HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<SqlClientStorageTests.Billing>(
            sqlServer,
            readCommittedSnapshot: true,
            Token
        );
}

// Competing writers with READ_COMMITTED_SNAPSHOT off, SQL Server's default for a new database: a
// plain read takes shared locks and waits for another transaction's uncommitted write.
//
// Only these proofs run in this mode: they cover every case in which an operation runs beside
// another transaction's uncommitted write. The cost: a plain read added later to a path that only
// one-session proofs cover is not tried with the snapshot off. EF is not run in this mode either.
// A context opens the connection and begins and ends the transaction, and the same stores send the
// same statements on it; EfContextCompetingWriterTests proves that path with the snapshot on.
public sealed class SqlClientLockingReadTests(SqlServerFixture sqlServer)
    : CompetingWriterBehaviour<SqlClientStorageTests.Billing>
{
    protected override async Task<
        ServerStorageHarness<SqlClientStorageTests.Billing>
    > HarnessAsync() =>
        await SqlServerBilling.SqlClientAsync<SqlClientStorageTests.Billing>(
            sqlServer,
            readCommittedSnapshot: false,
            Token
        );
}

// The storage behaviour suite on SQL Server through an EF context (EfContextHarness).
// EfContextCompetingWriterTests runs the rest of the suite this way. READ_COMMITTED_SNAPSHOT is on;
// SqlClientLockingReadTests says what runs with it off.
public sealed class EfContextStorageTests(SqlServerFixture sqlServer)
    : ServerStorageBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync() =>
        await EfContextHarness.CreateAsync(sqlServer);
}

// Competing writers through an EF context, the way EfContextStorageTests runs one session at a time.
public sealed class EfContextCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterBehaviour<EfContextStorageTests.BillingContext>
{
    protected override async Task<
        ServerStorageHarness<EfContextStorageTests.BillingContext>
    > HarnessAsync() => await EfContextHarness.CreateAsync(sqlServer);
}

public sealed class ArgumentTests()
    : ArgumentBehaviour<ArgumentTests.Billing>(
        new SqlClientHarness<Billing>("Server=unopened", new SqlConnection()),
        new UntouchableTransaction()
    )
{
    public sealed class Billing;
}

// The suite over registered storage on SQL Server.
public sealed class RegisteredStorageTests(SqlServerFixture sqlServer) : RegisteredStorageBehaviour
{
    protected override async Task<RegisteredStorageHarness> HarnessAsync()
    {
        var connection = new SqlConnection(
            await sqlServer.CreateDatabaseAsync(TestContext.Current.CancellationToken)
        );
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return new Harness(connection);
    }

    private sealed class Harness(SqlConnection connection) : RegisteredStorageHarness
    {
        public override DbConnection Connection => connection;

        public override Assembly Package => typeof(SqlServerMessagingSchema).Assembly;

        public override string BeginSql => "BEGIN TRANSACTION";

        public override string CreateSql(string prefix) =>
            string.Join(
                '\n',
                SqlServerMessagingSchema.CreateOutboxTableSql(Table(prefix, "outbox")),
                SqlServerMessagingSchema.CreateInboxTableSql(Table(prefix, "inbox")),
                SqlServerMessagingSchema.CreateWorkflowTableSql(Table(prefix, "workflows"))
            );

        public override IReadOnlyList<StorageRegistration> Registrations<TStore>(string prefix) =>
            [
                new(
                    nameof(SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutbox),
                    services => services.AddSqlServerOutbox<TStore>(Table(prefix, "outbox")),
                    $"outbox table dbo.{prefix}_outbox"
                ),
                new(
                    nameof(
                        SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDeadLetters
                    ),
                    services =>
                        services.AddSqlServerOutboxDeadLetters<TStore>(Table(prefix, "outbox")),
                    $"outbox table dbo.{prefix}_outbox"
                ),
                new(
                    nameof(SqlServerOutboxServiceCollectionExtensions.AddSqlServerOutboxDispatcher),
                    services =>
                        services.AddSqlServerOutboxDispatcher<TStore, RecordingPublisher>(
                            Table(prefix, "outbox"),
                            Dispatch
                        ),
                    $"outbox table dbo.{prefix}_outbox"
                ),
                new(
                    nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInbox),
                    services => services.AddSqlServerInbox<TStore>(Table(prefix, "inbox")),
                    $"inbox table dbo.{prefix}_inbox"
                ),
                new(
                    nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxDeadLetters),
                    services =>
                        services.AddSqlServerInboxDeadLetters<TStore>(Table(prefix, "inbox")),
                    $"inbox table dbo.{prefix}_inbox"
                ),
                new(
                    nameof(SqlServerInboxServiceCollectionExtensions.AddSqlServerInboxProcessor),
                    services =>
                        services.AddSqlServerInboxProcessor<TStore>(
                            Table(prefix, "inbox"),
                            TimeSpan.Zero
                        ),
                    $"inbox table dbo.{prefix}_inbox"
                ),
                new(
                    nameof(SqlServerWorkflowServiceCollectionExtensions.AddSqlServerWorkflow),
                    services =>
                        services.AddSqlServerWorkflow<TStore, Start<TStore>, State<TStore>>(
                            Table(prefix, "workflows"),
                            Definition<TStore>()
                        ),
                    $"workflow table dbo.{prefix}_workflows"
                ),
            ];

        public override ValueTask DisposeAsync() => connection.DisposeAsync();

        private static StorageTable Table(string prefix, string role) =>
            new("dbo", $"{prefix}_{role}");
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
