using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// READ_COMMITTED_SNAPSHOT off, SQL Server's default for a new database.
public sealed class SqlServerReceiptBehaviour(SqlServerFixture sqlServer)
    : ReceiptBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));

// READ_COMMITTED_SNAPSHOT on: ReadCommitted reads use row versions instead of shared locks.
public sealed class SqlServerSnapshotReceiptBehaviour(SqlServerFixture sqlServer)
    : ReceiptBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: true));

public sealed class SqlServerReceiptRegistrationBehaviour(SqlServerFixture sqlServer)
    : ReceiptRegistrationBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerReceiptTableBehaviour(SqlServerFixture sqlServer)
    : ReceiptTableBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));

public sealed class SqlServerMappedTableTests(SqlServerFixture sqlServer)
    : MappedTableBehaviour(new SqlServerMappedTableHarness(sqlServer));
