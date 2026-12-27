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

    // The outer exception is EF's advice to enable retries, so a retry strategy removes it.
    [Fact]
    public async Task SeveralSaves_InsideARetryStrategy_DeadlockWithoutTheOuterException()
    {
        var failure = await DeadlockSeveralSavesAsync(EnableRetries);

        AssertDeadlockedSave(failure, FailedSave[1..]);
    }

    // EF runs the header statement on another path than a save, and there the database's exception
    // comes bare.
    [Fact]
    public async Task ReadStreamChecks_InsideARetryStrategy_DeadlockWithTheBareSqlException()
    {
        var failure = await DeadlockChecksAfterSavesAsync(EnableRetries);

        AssertDeadlock(failure, FailedStatement[1..]);
    }

    private static void EnableRetries(DbContextOptionsBuilder options) =>
        options.UseSqlServer(server => server.EnableRetryOnFailure());
}
