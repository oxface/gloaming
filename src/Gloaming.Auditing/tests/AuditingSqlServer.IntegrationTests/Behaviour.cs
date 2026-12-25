using Gloaming.Auditing.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Auditing.SqlServer.IntegrationTests;

public sealed class SqlServerGuardTests(SqlServerFixture sqlServer)
    : GuardBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerTransactionTests(SqlServerFixture sqlServer)
    : TransactionBehaviour(new SqlServerDatabase(sqlServer));
