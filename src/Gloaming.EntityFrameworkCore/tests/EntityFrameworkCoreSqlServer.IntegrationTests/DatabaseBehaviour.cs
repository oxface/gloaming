using Gloaming.EntityFrameworkCore.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.EntityFrameworkCore.SqlServer.IntegrationTests;

public sealed class SqlServerDatabaseBehaviourTests(SqlServerFixture sqlServer)
    : DatabaseBehaviourTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerCallerTransactionTests(SqlServerFixture sqlServer)
    : CallerTransactionTests(new SqlServerDatabase(sqlServer));
