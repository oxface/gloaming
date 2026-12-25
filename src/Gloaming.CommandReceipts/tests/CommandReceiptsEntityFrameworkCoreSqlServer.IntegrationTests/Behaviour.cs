using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.EntityFrameworkCoreSqlServer.IntegrationTests;

public sealed class SqlServerMappedTableTests(SqlServerFixture sqlServer)
    : MappedTableBehaviour(new SqlServerHarness(sqlServer));
