using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Every operation's result where a session setting or a trigger of the consumer's changes what
// SqlClient reports, and at the compatibility levels that SQL Server 2022 has.
public sealed class RecurrenceResultTests(SqlServerFixture sqlServer)
    : RecurrenceSuite<BillingStore>
{
    [Theory]
    [InlineData(100)]
    [InlineData(120)]
    [InlineData(130)]
    [InlineData(160)]
    public async Task RecurrenceResults_AtEachCompatibilityLevel_AreUnchanged(int level)
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync($"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {level}");

        await AssertResultsAsync(harness, "SET NOCOUNT OFF");
    }

    // The trigger changes rows of its own and returns a result set, and the session reports no
    // counts.
    [Fact]
    public async Task RecurrenceResults_BesideATriggerAndWithNoCountOn_AreUnchanged()
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync("CREATE TABLE billing.audit (step int)");
        await harness.ExecuteAsync(
            $"""
            CREATE TRIGGER billing.audit_generations ON {harness.GenerationTable} AFTER INSERT, UPDATE AS
            BEGIN
                INSERT INTO billing.audit (step) VALUES (1), (2);
                SELECT N'other' AS definition, N'other' AS progress, 3 AS state;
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
        var key = Generation();
        await using var transaction = await harness.Storage.BeginAsync();
        await harness.ExecuteAsync(setting, transaction);
        var open = transaction.Transaction;

        await RegisterAsync(harness, open, key);
        Assert.Equal(new(1, 0, false), await PlanAsync(harness, open, key));
        Assert.Equal(new(0, 0, false), await PlanAsync(harness, open, key));
        Assert.Equal(new(1, false), await harness.Recurrence.StopAsync(open, key, 10, Token));
        Assert.Equal(new(0, false), await harness.Recurrence.StopAsync(open, key, 10, Token));
        await transaction.CommitAsync();
    }
}
