using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// READ_COMMITTED_SNAPSHOT off, SQL Server's default for a new database.
public sealed class SqlServerReceiptBehaviour(SqlServerFixture sqlServer)
    : ReceiptBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerReceiptContentionBehaviour(SqlServerFixture sqlServer)
    : ReceiptContentionBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));

// READ_COMMITTED_SNAPSHOT on: ReadCommitted reads use row versions instead of shared locks. Only a
// second open session can tell the difference, so only the contention class is derived again.
public sealed class SqlServerSnapshotReceiptContentionBehaviour(SqlServerFixture sqlServer)
    : ReceiptContentionBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: true));

// SQL Server refuses a statement at the snapshot level itself until the database allows the level.
public sealed class SqlServerReceiptIsolationBehaviour(SqlServerFixture sqlServer)
    : ReceiptIsolationBehaviour(
        new SqlServerHarness(sqlServer, readCommittedSnapshot: false, allowSnapshotIsolation: true)
    );

public sealed class SqlServerReceiptRegistrationBehaviour(SqlServerFixture sqlServer)
    : ReceiptRegistrationBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerReceiptTableBehaviour(SqlServerFixture sqlServer)
    : ReceiptTableBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerMappedTableTests(SqlServerFixture sqlServer)
    : MappedTableBehaviour(new SqlServerMappedTableHarness(sqlServer));

public sealed class SqlServerReceiptDriverCallTests()
    : CancelledDriverCallBehaviour(SqlServerHarness.Store, new CancelledSqlClient());

public sealed class SqlServerReceiptLockCallTests()
    : CancelledLockCallBehaviour(
        SqlServerHarness.Store,
        new CancelledSqlClient(),
        lockCall: DriverCall.Scalar
    );
