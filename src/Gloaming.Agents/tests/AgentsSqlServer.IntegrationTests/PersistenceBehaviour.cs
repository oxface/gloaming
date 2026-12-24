using AgentPersistenceDemo;
using Gloaming.Agents.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

// Share the container, while each test creates its own database.
[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.Agents.SqlServer.IntegrationTests;

public sealed class SqlServerPersistenceTests(SqlServerFixture sqlServer)
    : ServerPersistenceTests(new SqlServerDatabase(sqlServer))
{
    // sp_getapplock reports a refused lock as a negative return value rather than an error (-1
    // timeout, -2 cancelled, -3 deadlock victim, -999 call error), so the caller's work would
    // otherwise run unlocked.
    protected override async Task LockDocumentAsync(
        DemoContext database,
        CancellationToken cancellationToken
    )
    {
        // Not composed, so the batch runs as written inside the context's transaction.
        var granted = (
            await database
                .Database.SqlQueryRaw<int>(
                    """
                    DECLARE @result int;
                    EXEC @result = sp_getapplock @Resource = N'48201029', @LockMode = N'Exclusive',
                        @LockOwner = N'Transaction';
                    SELECT @result AS [Value]
                    """
                )
                .ToListAsync(cancellationToken)
        ).Single();
        if (granted < 0)
            throw new InvalidOperationException(
                $"SQL Server refused the document lock: sp_getapplock returned {granted}."
            );
    }

    protected override void AssertLockRefused(Exception refused) =>
        Assert.Equal(
            "SQL Server refused the document lock: sp_getapplock returned -1.",
            Assert.IsType<InvalidOperationException>(refused).Message
        );
}
