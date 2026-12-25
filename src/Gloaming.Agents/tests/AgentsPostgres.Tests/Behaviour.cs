using System.Data.Common;
using Gloaming.Agents.Behaviour;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.Postgres.Tests;

public sealed class PostgresPersistenceTests(PostgreSqlFixture postgres)
    : ServerPersistenceBehaviour(new PostgreSqlDatabase(postgres))
{
    protected override Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    ) => AdoptionJourney.LockAsync(database, cancellationToken);

    // lock_not_available: lock_timeout elapsed while waiting for the advisory lock.
    protected override void AssertLockRefused(Exception refused) =>
        Assert.Equal("55P03", Assert.IsAssignableFrom<DbException>(refused).SqlState);
}
