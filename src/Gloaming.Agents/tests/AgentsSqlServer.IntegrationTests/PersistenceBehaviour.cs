using Gloaming.Agents.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.Agents.SqlServer.IntegrationTests;

public sealed class SqlServerPersistenceTests(SqlServerFixture sqlServer)
    : ServerPersistenceTests(new SqlServerDatabase(sqlServer))
{
    protected override void AssertLockRefused(Exception refused) =>
        Assert.Equal(
            "SQL Server refused the document lock: sp_getapplock returned -1.",
            Assert.IsType<InvalidOperationException>(refused).Message
        );
}
