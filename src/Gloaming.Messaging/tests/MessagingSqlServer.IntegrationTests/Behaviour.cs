using System.Data.Common;
using System.Reflection;
using Gloaming.Messaging.MappingBehaviour;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The storage behaviour on SQL Server in full, through plain SqlClient, as a consumer without EF (or
// with Dapper, which adds only extension methods on the same connection) calls it: the caller opens
// each connection, begins and ends each transaction and creates the tables from the package's DDL.
// Nothing is registered and no DbContext exists. SqlClientTransactionTests has a case of its own and
// is in its own file.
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

// The second run through an EF context (EfContextHarness). What it is there for: EF begins, commits
// and rolls back each transaction, and the adapter's OpenDispatchConnectionAsync opens each
// dispatch connection. The stores get the same SqlClient objects as in the plain run, so of the
// other cases only those of EfContextOutboxCompetitionTests run again.
public sealed class EfContextStorageTests(SqlServerFixture sqlServer)
    : CallerBehaviour<EfContextStorageTests.BillingContext>
{
    // The store key and the caller's data access; it maps no Messaging table.
    public sealed class BillingContext(DbContextOptions<BillingContext> options)
        : DbContext(options);

    protected override async Task<StorageHarness<BillingContext>> HarnessAsync() =>
        await EfContextHarness.CreateAsync(sqlServer);
}

// The competing outbox cases through an EF context as well, an exception to the rule for second
// runs. They reach no adapter code that EfContextStorageTests does not, but that class passes with
// an OpenDispatchConnectionAsync that gives several contexts one connection, because its
// dispatchers never use it at the same time. The inbox cases open no dispatch connection, so they
// are left out.
public sealed class EfContextOutboxCompetitionTests(SqlServerFixture sqlServer)
    : OutboxCompetitionBehaviour<EfContextStorageTests.BillingContext>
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

// The mapping of the tables of SqlServerMessagingSchema.
public sealed class MappedTableTests(SqlServerFixture sqlServer)
    : MappedTableBehaviour(new SqlServerMappedTableHarness(sqlServer));

// The shared workflow classes. SqlServerWorkflowCompetitionTests and
// SqlServerWorkflowUnreadableRowTests have cases of their own and are in their own files.
public sealed class SqlServerWorkflowTurnTests(SqlServerFixture sqlServer)
    : WorkflowTurnBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowTransactionTests(SqlServerFixture sqlServer)
    : WorkflowTransactionBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowInboxTests(SqlServerFixture sqlServer)
    : WorkflowInboxBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowKeyTests(SqlServerFixture sqlServer)
    : WorkflowKeyBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowSerializationTests(SqlServerFixture sqlServer)
    : WorkflowSerializationBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowIsolationTests(SqlServerFixture sqlServer)
    : ServerWorkflowBehaviour(new SqlServerWorkflowHarness(sqlServer));

public sealed class SqlServerWorkflowCancellationTests(SqlServerFixture sqlServer)
    : ServerWorkflowCancellationBehaviour(new SqlServerWorkflowHarness(sqlServer));

// The shared verification of a table's columns. The other verification classes have cases of their
// own and are in their own files.
public sealed class ColumnVerificationTests(SqlServerFixture sqlServer)
    : ColumnVerificationBehaviour
{
    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
}
