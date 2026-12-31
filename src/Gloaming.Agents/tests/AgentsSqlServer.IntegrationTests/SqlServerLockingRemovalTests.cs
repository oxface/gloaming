using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Agents.SqlServer.IntegrationTests;

// A second run with READ_COMMITTED_SNAPSHOT off, where a read waits for a writer's open transaction
// instead of reading past it.
public sealed class SqlServerLockingRemovalTests(SqlServerFixture sqlServer)
    : CompetingRemovalBehaviour(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false))
{
    protected override Task MeetAsync(string connection, Task second) =>
        Provider.WaitForBlockedSessionAsync(connection, Token);
}
