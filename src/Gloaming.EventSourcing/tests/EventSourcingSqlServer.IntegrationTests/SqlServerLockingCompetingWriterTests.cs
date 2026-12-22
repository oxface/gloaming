using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

public sealed class SqlServerLockingCompetingWriterTests(SqlServerFixture sqlServer)
    : CompetingWriterTests(new SqlServerDatabase(sqlServer, readCommittedSnapshot: false));
