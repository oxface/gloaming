using Gloaming.CommandReceipts.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

public sealed class SqlServerReceiptTableBehaviour(SqlServerFixture sqlServer)
    : ReceiptTableBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));
