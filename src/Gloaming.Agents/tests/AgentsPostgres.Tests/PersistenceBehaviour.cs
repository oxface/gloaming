using System.Data.Common;
using AgentPersistenceDemo;
using Gloaming.Agents.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]

namespace Gloaming.Agents.Postgres.Tests;

public sealed class PostgresPersistenceTests(PostgreSqlFixture postgres)
    : ServerPersistenceTests(new PostgreSqlDatabase(postgres))
{
    protected override Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    ) => AdoptionJourney.LockAsync(database, cancellationToken);

    // lock_not_available: lock_timeout elapsed while waiting for the advisory lock.
    protected override void AssertLockRefused(Exception refused) =>
        Assert.Equal("55P03", Assert.IsAssignableFrom<DbException>(refused).SqlState);
}
