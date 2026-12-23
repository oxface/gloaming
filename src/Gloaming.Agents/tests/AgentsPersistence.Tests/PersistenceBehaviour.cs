using System.Data.Common;
using Gloaming.Agents.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]

namespace Gloaming.Agents.Persistence.Tests;

public sealed class PostgresPersistenceTests(PostgreSqlFixture postgres)
    : ServerPersistenceTests(new PostgreSqlDatabase(postgres))
{
    // lock_not_available: lock_timeout elapsed while waiting for the advisory lock.
    protected override void AssertLockRefused(Exception refused) =>
        Assert.Equal("55P03", Assert.IsAssignableFrom<DbException>(refused).SqlState);
}
