using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Every operation's result where a session setting or a trigger of the consumer's changes what
// SqlClient reports, and at the compatibility levels that SQL Server 2022 has.
public sealed class ContributionResultTests(SqlServerFixture sqlServer)
    : SchedulingSuite<BillingStore>
{
    [Theory]
    [InlineData(100)]
    [InlineData(120)]
    [InlineData(130)]
    [InlineData(160)]
    public async Task ContributionResults_AtEachCompatibilityLevel_AreUnchanged(int level)
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync($"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {level}");

        await AssertResultsAsync(harness, "SET NOCOUNT OFF");
    }

    // The triggers change rows of their own and return result sets, and the session reports no
    // counts.
    [Fact]
    public async Task ContributionResults_BesideATriggerAndWithNoCountOn_AreUnchanged()
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync("CREATE TABLE billing.audit (step int)");
        await harness.ExecuteAsync(
            $"""
            CREATE TRIGGER billing.audit_sets ON {harness.SetTable} AFTER INSERT, UPDATE AS
            BEGIN
                INSERT INTO billing.audit (step) VALUES (1), (2);
                SELECT 100 AS received, N'other' AS name, 3 AS state;
            END
            """
        );
        await harness.ExecuteAsync(
            $"""
            CREATE TRIGGER billing.audit_contributions ON {harness.ContributionTable} AFTER INSERT AS
            BEGIN
                INSERT INTO billing.audit (step) VALUES (3), (4);
                SELECT 100 AS received, N'other' AS name, 3 AS state;
            END
            """
        );

        await AssertResultsAsync(harness, "SET NOCOUNT ON");
        Assert.NotEqual(0, await harness.CountAsync("billing.audit"));
    }

    private static async Task AssertResultsAsync(
        SqlServerScheduling.Harness<BillingStore> harness,
        string setting
    )
    {
        var completed = Set();
        var timedOut = Set();
        var sets = harness.ContributionSets();
        await using var transaction = await harness.Storage.BeginAsync();
        await harness.ExecuteAsync(setting, transaction);

        await sets.RegisterAsync(transaction.Transaction, completed, Definition(), Token);
        Assert.Equal(ContributionResult.Accepted, await AddAsync("ana"));
        Assert.Equal(ContributionResult.Duplicate, await AddAsync("ana"));
        Assert.Equal(ContributionResult.Completed, await AddAsync("ben"));
        Assert.Equal(ContributionResult.AlreadyCompleted, await AddAsync("cyd"));

        await sets.RegisterAsync(transaction.Transaction, timedOut, Definition(), Token);
        Assert.Equal(
            ContributionTimeoutResult.TimedOut,
            await sets.TimeoutAsync(transaction.Transaction, timedOut, Due, Token)
        );
        await transaction.CommitAsync();

        Task<ContributionResult> AddAsync(string contributor) =>
            sets.AddAsync(transaction.Transaction, completed, contributor, Value(), Token);
    }

    protected override async Task<SchedulingHarness<BillingStore>> HarnessAsync() =>
        await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
}
