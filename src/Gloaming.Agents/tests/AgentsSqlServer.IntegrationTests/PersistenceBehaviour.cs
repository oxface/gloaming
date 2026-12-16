using Gloaming.Agents.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.Agents.SqlServer.IntegrationTests;

public sealed class SqlServerPersistenceTests(SqlServerFixture sqlServer)
    : PersistenceTests(new SqlServerDatabase(sqlServer));
