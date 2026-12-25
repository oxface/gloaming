using Gloaming.CommandReceipts.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

public sealed class SqlServerReceiptRegistrationBehaviour(SqlServerFixture sqlServer)
    : ReceiptRegistrationBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));
