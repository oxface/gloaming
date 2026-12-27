using System.Data.Common;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

// The shared deadlocks, plus what a retry strategy changes in the chain.
public sealed class SqlServerDeadlockTests(SqlServerFixture sqlServer)
    : DeadlockBehaviour(new SqlServerDatabase(sqlServer))
{
    // The limit, not the wish: without a retry strategy EF puts an InvalidOperationException around
    // the victim's failure, so a handler for DbUpdateException does not see it.
    protected override Type[] FailedSave =>
        [typeof(InvalidOperationException), typeof(DbUpdateException), typeof(SqlException)];

    protected override Type[] FailedStatement =>
        [typeof(InvalidOperationException), typeof(SqlException)];

    protected override bool IsDeadlock(DbException exception) =>
        exception is SqlException { Number: 1205 };

    // The outer exception is EF's advice to enable retries, so a retry strategy removes it, whatever
    // the operation was.
    [Fact]
    public async Task DeadlockVictim_InsideARetryStrategy_ThrowsWithoutTheOuterInvalidOperationException()
    {
        var failure = await DeadlockSeveralSavesAsync(options =>
            options.UseSqlServer(server => server.EnableRetryOnFailure())
        );

        AssertDeadlock(failure, FailedSave[1..]);
    }
}
