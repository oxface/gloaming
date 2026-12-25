using Gloaming.EntityFrameworkCore.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EntityFrameworkCore.SqlServer.IntegrationTests;

public sealed class SqlServerDatabaseBehaviourTests(SqlServerFixture sqlServer)
    : DatabaseBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerCallerTransactionTests(SqlServerFixture sqlServer)
    : CallerTransactionBehaviour(new SqlServerDatabase(sqlServer));
