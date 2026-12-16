using Gloaming.EventReactions.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.EventReactions.SqlServer.IntegrationTests;

public sealed class SqlServerSaveTests(SqlServerFixture sqlServer)
    : SaveTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerEventOrderingTests(SqlServerFixture sqlServer)
    : EventOrderingTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerAdHocSourceTests(SqlServerFixture sqlServer)
    : AdHocSourceTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRegistrationTests(SqlServerFixture sqlServer)
    : RegistrationTests(new SqlServerDatabase(sqlServer));
