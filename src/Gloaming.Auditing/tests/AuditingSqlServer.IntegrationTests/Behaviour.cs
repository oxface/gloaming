using Gloaming.Auditing.Behaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Auditing.SqlServer.IntegrationTests;

public sealed class SqlServerGuardTests(SqlServerFixture sqlServer)
    : GuardBehaviour(new SqlServerDatabase(sqlServer));

public sealed class SqlServerRemovalSqlTests(SqlServerFixture sqlServer)
    : RemovalSqlBehaviour(
        new SqlServerDatabase(sqlServer),
        """
        DELETE FROM operations.audit_entries
        WHERE id IN (
            SELECT TOP (1000) id FROM operations.audit_entries
            WHERE occurred_at < @before ORDER BY occurred_at);
        """
    );

public sealed class SqlServerTransactionTests(SqlServerFixture sqlServer)
    : TransactionBehaviour(new SqlServerDatabase(sqlServer));
