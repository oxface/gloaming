using Gloaming.Auditing.TestSupport;
using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.Auditing.SqlServer.IntegrationTests;

public sealed class SqlServerGuardTests(SqlServerFixture sqlServer)
    : GuardTests(new SqlServerDatabase(sqlServer));

public sealed class SqlServerTransactionTests(SqlServerFixture sqlServer)
    : TransactionTests(new SqlServerDatabase(sqlServer));
